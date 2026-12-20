using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    /// <summary>
    /// 支持多消费者并发 await 的 UniTask 扇出门闩：
    /// Cysharp UniTask 的 Preserve() 仅缓存完成后的结果，在任务未完成前仍不允许多个并发 awaiter 注册续体；
    /// 本工具为每个等待者分配独立的 UniTaskCompletionSource，支持并发 await 与单等待者独立取消。
    /// </summary>
    internal sealed class VFSSharedAsyncGate
    {
        private readonly object syncLock = new object();
        private readonly List<UniTaskCompletionSource> waiters = new List<UniTaskCompletionSource>(4);
        private bool isCompleted;
        private Exception failure;

        public async UniTask WaitAsync(CancellationToken ct = default)
        {
            UniTaskCompletionSource tcs;
            lock (syncLock)
            {
                if (isCompleted)
                {
                    if (failure != null)
                        ExceptionDispatchInfo.Capture(failure).Throw();
                    return;
                }

                ct.ThrowIfCancellationRequested();
                tcs = new UniTaskCompletionSource();
                waiters.Add(tcs);
            }

            if (ct.CanBeCanceled)
            {
                using (ct.Register(() => CancelWaiter(tcs, ct)))
                {
                    await tcs.Task;
                }
            }
            else
            {
                await tcs.Task;
            }
        }

        public void Complete()
        {
            UniTaskCompletionSource[] snapshot;
            lock (syncLock)
            {
                if (isCompleted)
                    return;
                isCompleted = true;
                snapshot = waiters.Count > 0 ? waiters.ToArray() : null;
                waiters.Clear();
            }

            if (snapshot != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].TrySetResult();
            }
        }

        public void Fail(Exception ex)
        {
            Exception recorded = ex ?? new InvalidOperationException("异步操作失败。");
            UniTaskCompletionSource[] snapshot;
            lock (syncLock)
            {
                if (isCompleted)
                    return;
                isCompleted = true;
                failure = recorded;
                snapshot = waiters.Count > 0 ? waiters.ToArray() : null;
                waiters.Clear();
            }

            if (snapshot != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].TrySetException(recorded);
            }
        }

        private void CancelWaiter(UniTaskCompletionSource tcs, CancellationToken ct)
        {
            bool removed;
            lock (syncLock)
            {
                removed = waiters.Remove(tcs);
            }
            if (removed)
                tcs.TrySetCanceled(ct);
        }
    }

    internal sealed class VFSSharedAsyncGate<T>
    {
        private readonly object syncLock = new object();
        private readonly List<UniTaskCompletionSource<T>> waiters = new List<UniTaskCompletionSource<T>>(4);
        private bool isCompleted;
        private T result;
        private Exception failure;

        public async UniTask<T> WaitAsync(CancellationToken ct = default)
        {
            UniTaskCompletionSource<T> tcs;
            lock (syncLock)
            {
                if (isCompleted)
                {
                    if (failure != null)
                        ExceptionDispatchInfo.Capture(failure).Throw();
                    return result;
                }

                ct.ThrowIfCancellationRequested();
                tcs = new UniTaskCompletionSource<T>();
                waiters.Add(tcs);
            }

            if (ct.CanBeCanceled)
            {
                using (ct.Register(() => CancelWaiter(tcs, ct)))
                {
                    return await tcs.Task;
                }
            }

            return await tcs.Task;
        }

        public void Complete(T value)
        {
            UniTaskCompletionSource<T>[] snapshot;
            lock (syncLock)
            {
                if (isCompleted)
                    return;
                isCompleted = true;
                result = value;
                snapshot = waiters.Count > 0 ? waiters.ToArray() : null;
                waiters.Clear();
            }

            if (snapshot != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].TrySetResult(value);
            }
        }

        public void Fail(Exception ex)
        {
            Exception recorded = ex ?? new InvalidOperationException("异步操作失败。");
            UniTaskCompletionSource<T>[] snapshot;
            lock (syncLock)
            {
                if (isCompleted)
                    return;
                isCompleted = true;
                failure = recorded;
                snapshot = waiters.Count > 0 ? waiters.ToArray() : null;
                waiters.Clear();
            }

            if (snapshot != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].TrySetException(recorded);
            }
        }

        private void CancelWaiter(UniTaskCompletionSource<T> tcs, CancellationToken ct)
        {
            bool removed;
            lock (syncLock)
            {
                removed = waiters.Remove(tcs);
            }
            if (removed)
                tcs.TrySetCanceled(ct);
        }
    }
}
