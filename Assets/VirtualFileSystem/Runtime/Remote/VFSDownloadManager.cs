using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    /// <summary>
    /// 共享下载协调器：
    /// 同一时刻对同一资源包的多个加载/预下载请求共享单次远端下载与租约计数；
    /// 仅当全部消费者取消时才终止底层远端下载。
    /// </summary>
    internal sealed class VFSDownloadManager
    {
        private sealed class SharedDownloadTask
        {
            public readonly CancellationTokenSource SharedCts = new CancellationTokenSource();
            public readonly List<IProgress<ulong>> ProgressListeners = new List<IProgress<ulong>>();
            public readonly VFSSharedAsyncGate<string> Gate = new VFSSharedAsyncGate<string>();
            public int ConsumerCount;
            public ulong LatestDownloadedBytes;
        }

        private readonly IFileStorage storage;
        private readonly IRemoteFileSource remoteSource;
        private readonly VFSPlayMode playMode;
        private readonly int maxBatchConcurrency;
        private readonly Dictionary<string, SharedDownloadTask> inFlight =
            new Dictionary<string, SharedDownloadTask>(StringComparer.OrdinalIgnoreCase);

        private bool isShutdown;

        public bool CanDownload => !isShutdown && playMode != VFSPlayMode.Standalone && remoteSource != null;
        public bool SupportsRangeResume => remoteSource != null && remoteSource.SupportsRangeResume;

        public VFSDownloadManager(
            IFileStorage storage,
            IRemoteFileSource remoteSource,
            VFSPlayMode playMode,
            int maxBatchConcurrency = 4)
        {
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
            this.remoteSource = remoteSource;
            this.playMode = playMode;
            this.maxBatchConcurrency = Math.Max(1, maxBatchConcurrency);
        }

        public async UniTask<string> EnsurePackageLocalAsync(
            VFSPackageInfo package,
            IProgress<ulong> downloadedBytesProgress = null,
            CancellationToken ct = default)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (isShutdown)
                throw new OperationCanceledException("VFS 已关闭。");

            ct.ThrowIfCancellationRequested();

            // 1. 优先检查本地持久化或随包目录
            if (storage.TryResolveLocalPackage(package, out string localPath, out bool isPersistent))
            {
                bool valid = await storage.VerifyLocalPackageAsync(package, localPath, isPersistent, ct);
                if (valid)
                {
                    downloadedBytesProgress?.Report(package.Size);
                    return localPath;
                }

                // 若持久化文件 MD5 损坏，先清除其缓存认证标记再尝试回退随包目录
                if (isPersistent)
                {
                    storage.InvalidateVerifiedPackage(package, deleteCorruptedPersistentFile: false);
                    string buildInPath = VFSPaths.GetBuildInPackagePath(package.FileName);
                    if (File.Exists(buildInPath) && (ulong)new FileInfo(buildInPath).Length == package.Size)
                    {
                        downloadedBytesProgress?.Report(package.Size);
                        return buildInPath;
                    }
                }
            }

            if (!CanDownload)
                throw new FileNotFoundException($"本地资源包缺失或校验失败（当前模式不允许远端下载）: {package.FileName}");

            // 2. 加入或创建共享下载任务
            if (!inFlight.TryGetValue(package.FileName, out SharedDownloadTask shared))
            {
                shared = new SharedDownloadTask();
                inFlight.Add(package.FileName, shared);
                ExecuteSharedDownloadAsync(package, shared).Forget();
            }

            shared.ConsumerCount++;
            if (downloadedBytesProgress != null)
            {
                shared.ProgressListeners.Add(downloadedBytesProgress);
                if (shared.LatestDownloadedBytes > 0)
                    downloadedBytesProgress.Report(shared.LatestDownloadedBytes);
            }

            bool consumerReleased = false;
            void ReleaseConsumer()
            {
                if (consumerReleased)
                    return;
                consumerReleased = true;

                if (downloadedBytesProgress != null)
                    shared.ProgressListeners.Remove(downloadedBytesProgress);

                shared.ConsumerCount--;
                if (shared.ConsumerCount <= 0 && !shared.SharedCts.IsCancellationRequested)
                    shared.SharedCts.Cancel();
            }

            try
            {
                if (ct.CanBeCanceled)
                {
                    using (ct.Register(ReleaseConsumer))
                        return await shared.Gate.WaitAsync(ct);
                }

                return await shared.Gate.WaitAsync();
            }
            finally
            {
                ReleaseConsumer();
            }
        }

        public VFSDownloadHandle CreateBatchDownload(List<VFSPackageInfo> packages)
        {
            var pending = new List<VFSPackageInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (packages != null)
            {
                for (int i = 0; i < packages.Count; i++)
                {
                    VFSPackageInfo pkg = packages[i];
                    if (pkg == null || !seen.Add(pkg.FileName))
                        continue;

                    // 仅纳入本地尚未就绪的资源包，使 PendingPackageCount / TotalBytes 精确反映待下载量
                    if (storage.TryResolveLocalPackage(pkg, out _, out _))
                        continue;

                    pending.Add(pkg);
                }
            }

            return new VFSDownloadHandle(pending, EnsurePackageLocalAsync, maxBatchConcurrency, () => SupportsRangeResume);
        }

        public void Shutdown()
        {
            isShutdown = true;
            foreach (SharedDownloadTask shared in inFlight.Values)
            {
                if (!shared.SharedCts.IsCancellationRequested)
                    shared.SharedCts.Cancel();
            }
            inFlight.Clear();
        }

        private async UniTaskVoid ExecuteSharedDownloadAsync(VFSPackageInfo package, SharedDownloadTask shared)
        {
            string tempPath = storage.GetTempDownloadPath(package);
            var sharedProgress = new DirectProgress(bytes =>
            {
                shared.LatestDownloadedBytes = bytes;
                for (int i = 0; i < shared.ProgressListeners.Count; i++)
                    shared.ProgressListeners[i].Report(bytes);
            });

            try
            {
                await remoteSource.DownloadPackageAsync(package, tempPath, sharedProgress, shared.SharedCts.Token);
                string finalPath = await storage.CommitDownloadedPackageAsync(package, tempPath, shared.SharedCts.Token);
                inFlight.Remove(package.FileName);
                shared.Gate.Complete(finalPath);
            }
            catch (Exception ex)
            {
                inFlight.Remove(package.FileName);
                shared.Gate.Fail(ex);
            }
            finally
            {
                inFlight.Remove(package.FileName);
                shared.SharedCts.Dispose();
            }
        }

        private sealed class DirectProgress : IProgress<ulong>
        {
            private readonly Action<ulong> handler;
            public DirectProgress(Action<ulong> handler) { this.handler = handler; }
            public void Report(ulong value) => handler(value);
        }
    }
}
