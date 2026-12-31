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
            public readonly VFSPackageInfo Package;
            public readonly CancellationTokenSource SharedCts = new CancellationTokenSource();
            public readonly List<IProgress<ulong>> ProgressListeners = new List<IProgress<ulong>>();
            public readonly VFSSharedAsyncGate<string> Gate = new VFSSharedAsyncGate<string>();
            public int ConsumerCount;
            public ulong LatestDownloadedBytes;
            public bool IsCanceling;
            public bool IsCompleted;

            public SharedDownloadTask(VFSPackageInfo package)
            {
                Package = package;
            }
        }

        private readonly IFileStorage storage;
        private readonly IRemoteFileSource remoteSource;
        private readonly VFSPlayMode playMode;
        private readonly int maxBatchConcurrency;
        private readonly Action onPackageCommitted;
        private readonly Dictionary<string, SharedDownloadTask> inFlight =
            new Dictionary<string, SharedDownloadTask>(StringComparer.OrdinalIgnoreCase);
        private readonly List<VFSDownloadHandle> activeBatchHandles = new List<VFSDownloadHandle>();
        private VFSSharedAsyncGate clearCacheGate;
        private int activeClearCacheCount;
        private int nextBatchId;

        private bool isShutdown;

        public bool CanDownload => !isShutdown && playMode != VFSPlayMode.Standalone && remoteSource != null;
        public bool SupportsRangeResume => remoteSource != null && remoteSource.SupportsRangeResume;

        public VFSDownloadManager(
            IFileStorage storage,
            IRemoteFileSource remoteSource,
            VFSPlayMode playMode,
            int maxBatchConcurrency = 4,
            Action onPackageCommitted = null)
        {
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
            this.remoteSource = remoteSource;
            this.playMode = playMode;
            this.maxBatchConcurrency = Math.Max(1, maxBatchConcurrency);
            this.onPackageCommitted = onPackageCommitted;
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
                        VFSDiagnosticsTracker.RecordEvent(
                            VFSDiagnosticEventLevel.Warning,
                            "Package",
                            $"持久化包校验失败，已回退随包副本: {package.PackageName}");
                        downloadedBytesProgress?.Report(package.Size);
                        return buildInPath;
                    }
                }
            }

            if (!CanDownload)
                throw new FileNotFoundException($"本地资源包缺失或校验失败（当前模式不允许远端下载）: {package.FileName}");

            // 若当前正执行 ClearAllCacheAsync 后台清理，先等待清理完成再启动新下载，防止新断点被清理线程误删
            while (clearCacheGate != null)
            {
                await clearCacheGate.WaitAsync(ct);
                if (isShutdown)
                    throw new OperationCanceledException("VFS 下载管理器已关闭。");
            }

            // 若同包存在正在取消退出的旧任务，先等待其彻底退出释放 .download 临时文件后再建新任务，
            // 避免瞬间 Pause -> Resume 误加入即将取消的旧任务或并发写同一临时文件
            while (inFlight.TryGetValue(package.FileName, out SharedDownloadTask canceling) && canceling.IsCanceling)
            {
                try
                {
                    string completedPath = await canceling.Gate.WaitAsync(ct);
                    if (!string.IsNullOrEmpty(completedPath))
                        return completedPath;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }

                if (isShutdown)
                    throw new OperationCanceledException("VFS 下载管理器已关闭。");
            }

            // 2. 加入或创建共享下载任务
            if (!inFlight.TryGetValue(package.FileName, out SharedDownloadTask shared))
            {
                shared = new SharedDownloadTask(package);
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
                if (shared.ConsumerCount <= 0 && !shared.IsCompleted && !shared.SharedCts.IsCancellationRequested)
                {
                    shared.IsCanceling = true;
                    shared.SharedCts.Cancel();
                }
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

            return new VFSDownloadHandle(
                pending,
                EnsurePackageLocalAsync,
                maxBatchConcurrency,
                () => SupportsRangeResume,
                onStartingCallback: RegisterStartedBatchHandle);
        }

        private bool RegisterStartedBatchHandle(VFSDownloadHandle handle)
        {
            if (isShutdown)
                return false;

            handle.BatchId = ++nextBatchId;
            activeBatchHandles.Add(handle);
            handle.Completed += h => activeBatchHandles.Remove(h);
            return true;
        }

        public VFSDownloadStateSnapshot CaptureSnapshot()
        {
            double totalSpeed = 0d;
            VFSDownloadBatchSnapshot[] batchSnapshots;
            if (activeBatchHandles.Count > 0)
            {
                batchSnapshots = new VFSDownloadBatchSnapshot[activeBatchHandles.Count];
                for (int i = 0; i < activeBatchHandles.Count; i++)
                {
                    VFSDownloadHandle b = activeBatchHandles[i];
                    double speed = b.SpeedBytesPerSecond;
                    totalSpeed += speed;
                    batchSnapshots[i] = new VFSDownloadBatchSnapshot(
                        b.BatchId,
                        b.Status,
                        b.IsPaused,
                        b.CompletedCount,
                        b.TotalCount,
                        b.DownloadedBytes,
                        b.TotalBytes,
                        b.Progress,
                        speed);
                }
            }
            else
            {
                batchSnapshots = Array.Empty<VFSDownloadBatchSnapshot>();
            }

            List<VFSDownloadPackageSnapshot> pkgSnapshots = null;
            bool rangeSupported = SupportsRangeResume;
            foreach (KeyValuePair<string, SharedDownloadTask> kvp in inFlight)
            {
                SharedDownloadTask task = kvp.Value;
                if (task.IsCompleted || task.Package == null)
                    continue;

                if (pkgSnapshots == null)
                    pkgSnapshots = new List<VFSDownloadPackageSnapshot>(inFlight.Count);

                ulong totalBytes = task.Package.Size;
                ulong dlBytes = Math.Min(task.LatestDownloadedBytes, totalBytes);
                float progress = totalBytes > 0 ? Math.Min(1f, (float)((double)dlBytes / totalBytes)) : 0f;
                pkgSnapshots.Add(new VFSDownloadPackageSnapshot(
                    task.Package.PackageName,
                    task.Package.FileName,
                    dlBytes,
                    totalBytes,
                    progress,
                    task.ConsumerCount,
                    task.IsCanceling,
                    rangeSupported));
            }

            return new VFSDownloadStateSnapshot(
                canDownload: CanDownload,
                supportsRangeResume: rangeSupported,
                totalSpeedBytesPerSecond: totalSpeed,
                batches: batchSnapshots,
                inFlightPackages: pkgSnapshots != null ? (IReadOnlyList<VFSDownloadPackageSnapshot>)pkgSnapshots : Array.Empty<VFSDownloadPackageSnapshot>());
        }

        public void BeginCacheClearBarrier()
        {
            activeClearCacheCount++;
            if (clearCacheGate == null)
                clearCacheGate = new VFSSharedAsyncGate();
        }

        public void EndCacheClearBarrier()
        {
            if (activeClearCacheCount > 0)
                activeClearCacheCount--;
            if (activeClearCacheCount == 0 && clearCacheGate != null)
            {
                VFSSharedAsyncGate gate = clearCacheGate;
                clearCacheGate = null;
                gate.Complete();
            }
        }

        public void CollectInFlightPackageFileNames(HashSet<string> target)
        {
            if (target == null)
                return;

            foreach (KeyValuePair<string, SharedDownloadTask> kvp in inFlight)
            {
                if (!kvp.Value.IsCompleted)
                    target.Add(kvp.Key);
            }
        }

        public void Shutdown()
        {
            isShutdown = true;

            VFSDownloadHandle[] batches = activeBatchHandles.ToArray();
            activeBatchHandles.Clear();
            for (int i = 0; i < batches.Length; i++)
            {
                try
                {
                    batches[i].Cancel();
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogException(ex);
                }
            }

            foreach (SharedDownloadTask shared in inFlight.Values)
            {
                if (!shared.IsCompleted && !shared.SharedCts.IsCancellationRequested)
                    shared.SharedCts.Cancel();
            }
            inFlight.Clear();

            VFSSharedAsyncGate gate = clearCacheGate;
            clearCacheGate = null;
            activeClearCacheCount = 0;
            gate?.Complete();
        }

        private async UniTaskVoid ExecuteSharedDownloadAsync(VFSPackageInfo package, SharedDownloadTask shared)
        {
            string finalPath = null;
            Exception failure = null;
            try
            {
                string tempPath = storage.GetTempDownloadPath(package);
                var sharedProgress = new DirectProgress(bytes =>
                {
                    shared.LatestDownloadedBytes = bytes;
                    for (int i = 0; i < shared.ProgressListeners.Count; i++)
                        shared.ProgressListeners[i].Report(bytes);
                });

                await remoteSource.DownloadPackageAsync(package, tempPath, sharedProgress, shared.SharedCts.Token);
                finalPath = await storage.CommitDownloadedPackageAsync(package, tempPath, shared.SharedCts.Token);
                onPackageCommitted?.Invoke();
            }
            catch (Exception ex)
            {
                failure = ex;
                if (!(ex is OperationCanceledException))
                {
                    VFSDiagnosticsTracker.RecordEvent(
                        VFSDiagnosticEventLevel.Error,
                        "Download",
                        $"下载失败 [{package.PackageName}]: {ex.Message}");
                }
            }
            finally
            {
                shared.IsCompleted = true;
                if (inFlight.TryGetValue(package.FileName, out SharedDownloadTask current) && ReferenceEquals(current, shared))
                    inFlight.Remove(package.FileName);
                shared.SharedCts.Dispose();
            }

            if (failure != null)
                shared.Gate.Fail(failure);
            else
                shared.Gate.Complete(finalPath);
        }

        private sealed class DirectProgress : IProgress<ulong>
        {
            private readonly Action<ulong> handler;
            public DirectProgress(Action<ulong> handler) { this.handler = handler; }
            public void Report(ulong value) => handler(value);
        }
    }
}
