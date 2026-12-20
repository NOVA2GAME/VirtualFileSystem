using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// 批量预下载句柄：
    /// - 创建后处于未启动状态，可在 Start() 前读取 PendingPackageCount / TotalBytes 展示更新提示；
    /// - 暂停时立刻中止本句柄在途下载尝试：通过 VFSDownloadManager 统一消费者计数，
    ///   仅当该包无其他上游消费者时真正中止底层 HTTP 请求（支持 Range 保留 .download 断点，不支持则丢弃重下）。
    /// </summary>
    public sealed class VFSDownloadHandle
    {
        private readonly List<VFSPackageInfo> targetPackages;
        private readonly LinkedList<int> pendingIndices = new LinkedList<int>();
        private readonly List<CancellationTokenSource> activeAttemptCts = new List<CancellationTokenSource>();
        private readonly Func<VFSPackageInfo, IProgress<ulong>, CancellationToken, UniTask<string>> ensurePackageLocalFunc;
        private readonly Func<bool> supportsRangeResumeGetter;
        private readonly CancellationTokenSource cancelCts = new CancellationTokenSource();
        private readonly VFSSharedAsyncGate completionGate = new VFSSharedAsyncGate();
        private readonly ulong[] perPackageDownloaded;
        private readonly int maxBatchConcurrency;

        private bool started;
        private bool isPaused;
        private UniTaskCompletionSource resumeSignal;
        private float startRealtime;

        public VFSStatus Status { get; private set; } = VFSStatus.None;
        public string Error { get; private set; }
        public int PendingPackageCount => targetPackages.Count;
        public int TotalCount => targetPackages.Count;
        public int CompletedCount { get; private set; }
        public ulong TotalBytes { get; }
        public ulong DownloadedBytes { get; private set; }
        public bool IsPaused => isPaused;

        public double SpeedBytesPerSecond
        {
            get
            {
                if (!started || isPaused || DownloadedBytes == 0)
                    return 0d;
                float elapsed = Time.realtimeSinceStartup - startRealtime;
                return elapsed > 0.05f ? DownloadedBytes / (double)elapsed : 0d;
            }
        }

        public bool IsDone =>
            Status == VFSStatus.Succeed ||
            Status == VFSStatus.Failed ||
            Status == VFSStatus.Canceled;

        public bool IsSucceed => Status == VFSStatus.Succeed;

        public float Progress
        {
            get
            {
                if (IsDone && Status == VFSStatus.Succeed)
                    return 1f;
                if (TotalBytes == 0)
                    return TotalCount == 0 ? 1f : (float)CompletedCount / TotalCount;
                return Math.Min(1f, (float)((double)DownloadedBytes / TotalBytes));
            }
        }

        public event Action<VFSDownloadHandle> Completed;

        internal VFSDownloadHandle(
            List<VFSPackageInfo> packages,
            Func<VFSPackageInfo, IProgress<ulong>, CancellationToken, UniTask<string>> ensurePackageLocalFunc,
            int maxBatchConcurrency = 4,
            Func<bool> supportsRangeResumeGetter = null)
        {
            targetPackages = packages ?? new List<VFSPackageInfo>();
            this.ensurePackageLocalFunc = ensurePackageLocalFunc ?? throw new ArgumentNullException(nameof(ensurePackageLocalFunc));
            this.maxBatchConcurrency = Math.Max(1, maxBatchConcurrency);
            this.supportsRangeResumeGetter = supportsRangeResumeGetter;
            perPackageDownloaded = new ulong[targetPackages.Count];

            ulong sum = 0;
            for (int i = 0; i < targetPackages.Count; i++)
            {
                sum += targetPackages[i].Size;
                pendingIndices.AddLast(i);
            }
            TotalBytes = sum;
        }

        /// <summary>启动批量下载（幂等；若未手动调用，直接 await / ToUniTask 也会自动启动）。</summary>
        public void Start()
        {
            if (started || IsDone)
                return;

            started = true;
            Status = VFSStatus.Loading;
            startRealtime = Time.realtimeSinceStartup;
            RunAsync().Forget();
        }

        /// <summary>
        /// 立刻暂停下载：中止本句柄当前所有在途下载尝试（无其他共享消费者时底层 HTTP 立即中止）；
        /// 支持 Range 的远端保留 .download 断点，不支持 Range 的远端丢弃当前未完成整包并在 Resume 时重下。
        /// </summary>
        public void Pause()
        {
            if (IsDone || isPaused)
                return;

            isPaused = true;
            resumeSignal = new UniTaskCompletionSource();

            CancellationTokenSource[] snapshot = activeAttemptCts.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    if (!snapshot[i].IsCancellationRequested)
                        snapshot[i].Cancel();
                }
                catch
                {
                }
            }
        }

        public void Resume()
        {
            if (IsDone || !isPaused)
                return;

            isPaused = false;
            UniTaskCompletionSource signal = resumeSignal;
            resumeSignal = null;
            signal?.TrySetResult();
        }

        public void Cancel()
        {
            if (IsDone)
                return;

            if (!started)
            {
                Finish(VFSStatus.Canceled, "批量下载已取消。");
                return;
            }

            if (!cancelCts.IsCancellationRequested)
                cancelCts.Cancel();

            if (isPaused)
                Resume();
        }

        public async UniTask<VFSDownloadHandle> ToUniTask(CancellationToken ct = default)
        {
            if (!started && !IsDone)
                Start();

            if (IsDone)
                return this;

            if (ct.CanBeCanceled)
            {
                using (ct.Register(Cancel))
                    await completionGate.WaitAsync();
            }
            else
            {
                await completionGate.WaitAsync();
            }

            return this;
        }

        public UniTask<VFSDownloadHandle>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        private async UniTaskVoid RunAsync()
        {
            try
            {
                if (targetPackages.Count == 0)
                {
                    Finish(VFSStatus.Succeed, null);
                    return;
                }

                int workerCount = Math.Min(maxBatchConcurrency, targetPackages.Count);
                var workers = new List<UniTask>(workerCount);
                for (int w = 0; w < workerCount; w++)
                    workers.Add(WorkerLoopAsync());

                await UniTask.WhenAll(workers);
                Finish(VFSStatus.Succeed, null);
            }
            catch (OperationCanceledException)
            {
                Finish(VFSStatus.Canceled, "批量下载已取消。");
            }
            catch (Exception ex)
            {
                Cancel();
                Finish(VFSStatus.Failed, ex.Message);
            }
        }

        private async UniTask WorkerLoopAsync()
        {
            CancellationToken cancelToken = cancelCts.Token;
            while (true)
            {
                cancelToken.ThrowIfCancellationRequested();

                while (isPaused)
                {
                    UniTaskCompletionSource signal = resumeSignal;
                    if (signal != null)
                        await signal.Task;
                    cancelToken.ThrowIfCancellationRequested();
                }

                if (pendingIndices.Count == 0)
                    return;

                int index = pendingIndices.First.Value;
                pendingIndices.RemoveFirst();

                VFSPackageInfo pkg = targetPackages[index];
                int capturedIndex = index;

                using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken))
                {
                    CancellationToken attemptToken = attemptCts.Token;
                    var progress = new AttemptProgress(bytes =>
                    {
                        if (isPaused || attemptToken.IsCancellationRequested)
                            return;
                        UpdatePackageProgress(capturedIndex, bytes, pkg.Size);
                    });

                    activeAttemptCts.Add(attemptCts);
                    try
                    {
                        await ensurePackageLocalFunc(pkg, progress, attemptToken);
                        UpdatePackageProgress(capturedIndex, pkg.Size, pkg.Size);
                        CompletedCount++;
                    }
                    catch (OperationCanceledException) when (isPaused && !cancelToken.IsCancellationRequested)
                    {
                        // 主动暂停：归还包到队首等待 Resume；若不支持 Range 则重置该包进度以便从 0 重下
                        pendingIndices.AddFirst(capturedIndex);
                        if (supportsRangeResumeGetter != null && !supportsRangeResumeGetter())
                            ResetPackageProgress(capturedIndex);
                    }
                    finally
                    {
                        activeAttemptCts.Remove(attemptCts);
                    }
                }
            }
        }

        private void UpdatePackageProgress(int index, ulong downloaded, ulong maxSize)
        {
            ulong clamped = Math.Min(downloaded, maxSize);
            ulong prev = perPackageDownloaded[index];
            if (clamped <= prev)
                return;

            perPackageDownloaded[index] = clamped;
            DownloadedBytes += (clamped - prev);
        }

        private void ResetPackageProgress(int index)
        {
            ulong prev = perPackageDownloaded[index];
            if (prev == 0)
                return;

            perPackageDownloaded[index] = 0;
            DownloadedBytes = DownloadedBytes >= prev ? DownloadedBytes - prev : 0;
        }

        private void Finish(VFSStatus finalStatus, string error)
        {
            if (IsDone)
                return;

            Status = finalStatus;
            Error = error;
            isPaused = false;
            resumeSignal?.TrySetResult();
            resumeSignal = null;
            cancelCts.Dispose();
            completionGate.Complete();

            Action<VFSDownloadHandle> callback = Completed;
            Completed = null;
            callback?.Invoke(this);
        }

        private sealed class AttemptProgress : IProgress<ulong>
        {
            private readonly Action<ulong> handler;
            public AttemptProgress(Action<ulong> handler) { this.handler = handler; }
            public void Report(ulong value) => handler(value);
        }
    }
}
