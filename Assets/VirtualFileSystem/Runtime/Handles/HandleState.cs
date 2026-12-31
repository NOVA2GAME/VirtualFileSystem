using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// 句柄内部租约状态（池化复用 + generation 令牌防重复释放与悬挂引用）。
    /// 同步句柄与异步句柄共享同一套轻量租约实现。
    /// </summary>
    internal sealed class HandleState
    {
        private static readonly Stack<HandleState> Pool = new Stack<HandleState>(64);

        private int generation = 1;
        private long trackingId;
        private bool returnToPoolOnRelease = true;
        private Action onRelease;
        private Action onCancel;
        private Action<bool> onAllowSceneActivationChanged;
        private Func<float> progressGetter;
        private bool allowSceneActivation = true;
        private VFSSharedAsyncGate completionGate;
        private event Action completedInternal;

        public int Generation => generation;
        public long TrackingId => trackingId;
        public VFSStatus Status { get; private set; }
        public string Error { get; private set; }
        public UnityEngine.Object AssetResult { get; private set; }
        public UnityEngine.Object[] SubAssetsResult { get; private set; }
        public string RawFilePathResult { get; private set; }
        public Func<bool, byte[]> RawBytesReader { get; private set; }
        public Func<byte[]> RawBytesCacher { get; private set; }
        public Scene SceneResult { get; private set; }
        public GameObject InstanceResult { get; private set; }
        public Component ComponentResult { get; private set; }
        public bool IsReleased { get; private set; }

        public bool IsDone =>
            Status == VFSStatus.Succeed ||
            Status == VFSStatus.Failed ||
            Status == VFSStatus.Canceled;

        public float Progress
        {
            get
            {
                if (IsDone)
                    return 1f;
                return progressGetter != null ? progressGetter() : 0f;
            }
        }

        private HandleState()
        {
        }

        public static HandleState Rent(
            Action releaseCallback,
            Action cancelCallback = null,
            Func<float> progressCallback = null,
            Action<bool> allowSceneActivationCallback = null,
            bool initialAllowSceneActivation = true,
            bool returnToPool = true)
        {
            HandleState state = Pool.Count > 0 ? Pool.Pop() : new HandleState();
            state.trackingId = 0;
            state.IsReleased = false;
            state.returnToPoolOnRelease = returnToPool;
            state.Status = VFSStatus.Loading;
            state.Error = null;
            state.AssetResult = null;
            state.SubAssetsResult = null;
            state.RawFilePathResult = null;
            state.RawBytesReader = null;
            state.RawBytesCacher = null;
            state.SceneResult = default;
            state.InstanceResult = null;
            state.ComponentResult = null;
            state.onRelease = releaseCallback;
            state.onCancel = cancelCallback;
            state.progressGetter = progressCallback;
            state.onAllowSceneActivationChanged = allowSceneActivationCallback;
            state.allowSceneActivation = initialAllowSceneActivation;
            state.completionGate = null;
            state.completedInternal = null;
            return state;
        }

        public static HandleState CreateImmediateFailure(string error, bool returnToPool = true)
        {
            HandleState state = Rent(null, returnToPool: returnToPool);
            state.MarkFailed(error);
            return state;
        }

        public static HandleState CreateImmediateAssetSuccess(UnityEngine.Object asset, Action releaseCallback)
        {
            HandleState state = Rent(releaseCallback);
            state.MarkAssetSucceeded(asset);
            return state;
        }

        public static HandleState CreateImmediateSubAssetsSuccess(UnityEngine.Object[] assets, Action releaseCallback)
        {
            HandleState state = Rent(releaseCallback);
            state.MarkSubAssetsSucceeded(assets);
            return state;
        }

        public static HandleState CreateImmediateRawSuccess(
            string filePath,
            Func<bool, byte[]> bytesReader,
            Func<byte[]> bytesCacher,
            Action releaseCallback)
        {
            HandleState state = Rent(releaseCallback);
            state.MarkRawSucceeded(filePath, bytesReader, bytesCacher);
            return state;
        }

        public static HandleState CreateImmediateSceneSuccess(Scene scene)
        {
            HandleState state = Rent(null, returnToPool: false);
            state.MarkSceneSucceeded(scene);
            return state;
        }

        public static HandleState CreateImmediateInstanceSuccess(GameObject instance)
        {
            HandleState state = Rent(null, returnToPool: false);
            state.MarkInstanceSucceeded(instance);
            return state;
        }

        public bool IsValid(int expectedGeneration)
        {
            return !IsReleased && generation == expectedGeneration;
        }

        public void MarkAssetSucceeded(UnityEngine.Object asset)
        {
            if (IsReleased || IsDone)
                return;

            AssetResult = asset;
            Status = VFSStatus.Succeed;
            CompleteAndNotify();
        }

        public void MarkSubAssetsSucceeded(UnityEngine.Object[] assets)
        {
            if (IsReleased || IsDone)
                return;

            SubAssetsResult = assets ?? Array.Empty<UnityEngine.Object>();
            Status = VFSStatus.Succeed;
            CompleteAndNotify();
        }

        public void MarkRawSucceeded(string filePath, Func<bool, byte[]> bytesReader, Func<byte[]> bytesCacher)
        {
            if (IsReleased || IsDone)
                return;

            RawFilePathResult = filePath;
            RawBytesReader = bytesReader;
            RawBytesCacher = bytesCacher;
            Status = VFSStatus.Succeed;
            CompleteAndNotify();
        }

        public void MarkSceneSucceeded(Scene scene)
        {
            if (IsReleased || IsDone)
                return;

            SceneResult = scene;
            Status = VFSStatus.Succeed;
            CompleteAndNotify();
        }

        public void MarkInstanceSucceeded(GameObject instance, Component component = null)
        {
            if (IsReleased || IsDone)
                return;

            InstanceResult = instance;
            ComponentResult = component;
            Status = VFSStatus.Succeed;
            CompleteAndNotify();
        }

        public void SetTrackingId(long id)
        {
            trackingId = id;
        }

        private void UntrackIfNeeded()
        {
            long id = trackingId;
            if (id > 0)
            {
                trackingId = 0;
                VFSDiagnosticsTracker.UntrackHandle(id);
            }
        }

        public void MarkFailed(string error)
        {
            if (IsReleased || IsDone)
                return;

            Error = string.IsNullOrEmpty(error) ? "资源加载失败。" : error;
            Status = VFSStatus.Failed;
            UntrackIfNeeded();
            VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Error, "Load", Error);
            VirtualFileSystem.LogLoadErrorIfEnabled(Error);
            CompleteAndNotify();
        }

        public void MarkCanceled(string reason = null)
        {
            if (IsReleased || IsDone)
                return;

            Error = string.IsNullOrEmpty(reason) ? "资源加载已取消。" : reason;
            Status = VFSStatus.Canceled;
            UntrackIfNeeded();
            CompleteAndNotify();
        }

        public void SubscribeCompleted(int expectedGeneration, Action callback)
        {
            if (callback == null || !IsValid(expectedGeneration))
                return;

            if (IsDone)
            {
                callback();
                return;
            }

            completedInternal += callback;
        }

        public UniTask WaitForDoneAsync(int expectedGeneration)
        {
            if (!IsValid(expectedGeneration) || IsDone)
                return UniTask.CompletedTask;

            if (completionGate == null)
                completionGate = new VFSSharedAsyncGate();

            return completionGate.WaitAsync();
        }

        public bool GetAllowSceneActivation(int expectedGeneration)
        {
            return IsValid(expectedGeneration) && allowSceneActivation;
        }

        public void SetAllowSceneActivation(int expectedGeneration, bool value)
        {
            if (!IsValid(expectedGeneration) || IsDone)
                return;

            allowSceneActivation = value;
            onAllowSceneActivationChanged?.Invoke(value);
        }

        public void Cancel(int expectedGeneration)
        {
            if (!IsValid(expectedGeneration) || IsDone)
                return;

            Action cancel = onCancel;
            onCancel = null;
            MarkCanceled();
            cancel?.Invoke();
        }

        public void Release(int expectedGeneration)
        {
            if (IsReleased || generation != expectedGeneration)
                return;

            IsReleased = true;
            generation = generation == int.MaxValue ? 1 : generation + 1;
            UntrackIfNeeded();

            Action release = onRelease;
            onRelease = null;
            onCancel = null;
            onAllowSceneActivationChanged = null;
            progressGetter = null;
            AssetResult = null;
            SubAssetsResult = null;
            RawFilePathResult = null;
            RawBytesReader = null;
            RawBytesCacher = null;
            SceneResult = default;
            InstanceResult = null;
            ComponentResult = null;
            completedInternal = null;

            VFSSharedAsyncGate gate = completionGate;
            completionGate = null;
            gate?.Complete();

            try
            {
                release?.Invoke();
            }
            finally
            {
                if (returnToPoolOnRelease && Pool.Count < 256)
                    Pool.Push(this);
            }
        }

        private void CompleteAndNotify()
        {
            VFSSharedAsyncGate gate = completionGate;
            completionGate = null;

            Action callback = completedInternal;
            completedInternal = null;

            try
            {
                callback?.Invoke();
            }
            finally
            {
                gate?.Complete();
            }
        }
    }
}
