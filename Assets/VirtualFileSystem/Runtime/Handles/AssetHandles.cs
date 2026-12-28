using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    // =========================================================================
    // 同步句柄（不提供 GetAwaiter / Task / IEnumerator，从编译期杜绝误 await）
    // =========================================================================

    public readonly struct AssetHandle : IDisposable, IEquatable<AssetHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public string Error => IsValid ? state.Error : null;
        public UnityEngine.Object Asset => IsSucceed ? state.AssetResult : null;

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        public bool Equals(AssetHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AssetHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AssetHandle left, AssetHandle right) => left.Equals(right);
        public static bool operator !=(AssetHandle left, AssetHandle right) => !left.Equals(right);
    }

    public readonly struct AssetHandle<T> : IDisposable, IEquatable<AssetHandle<T>> where T : UnityEngine.Object
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public string Error => IsValid ? state.Error : null;
        public T Asset => IsSucceed ? state.AssetResult as T : null;

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        public bool Equals(AssetHandle<T> other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AssetHandle<T> other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AssetHandle<T> left, AssetHandle<T> right) => left.Equals(right);
        public static bool operator !=(AssetHandle<T> left, AssetHandle<T> right) => !left.Equals(right);
    }

    public readonly struct SubAssetsHandle<T> : IDisposable, IEquatable<SubAssetsHandle<T>> where T : UnityEngine.Object
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal SubAssetsHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public string Error => IsValid ? state.Error : null;

        public IReadOnlyList<T> Assets =>
            IsSucceed ? (state.SubAssetsResult as T[] ?? SubAssetHandleHelper.CastArray<T>(state.SubAssetsResult)) : Array.Empty<T>();

        public bool TryGet(string subAssetName, out T asset)
        {
            asset = null;
            if (!IsSucceed || string.IsNullOrEmpty(subAssetName))
                return false;
            return SubAssetHandleHelper.TryFindByName(state.SubAssetsResult, subAssetName, out asset);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        public bool Equals(SubAssetsHandle<T> other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is SubAssetsHandle<T> other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(SubAssetsHandle<T> left, SubAssetsHandle<T> right) => left.Equals(right);
        public static bool operator !=(SubAssetsHandle<T> left, SubAssetsHandle<T> right) => !left.Equals(right);
    }

    /// <summary>
    /// 同步 Raw 原始文件句柄：默认仅定位并锁定本地物理路径（零多余内存拷贝），
    /// 按需读取字节、文本或文件流，并支持业务显式选择性缓存到内存。
    /// </summary>
    public readonly struct RawAssetHandle : IDisposable, IEquatable<RawAssetHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal RawAssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public string Error => IsValid ? state.Error : null;
        public string FilePath => IsSucceed ? state.RawFilePathResult : null;

        public byte[] ReadAllBytes(bool cacheInMemory = false)
        {
            if (!IsSucceed)
                return null;
            return state.RawBytesReader != null
                ? state.RawBytesReader(cacheInMemory)
                : (!string.IsNullOrEmpty(state.RawFilePathResult) ? File.ReadAllBytes(state.RawFilePathResult) : null);
        }

        public byte[] CacheBytes()
        {
            if (!IsSucceed)
                return null;
            return state.RawBytesCacher != null ? state.RawBytesCacher() : ReadAllBytes(cacheInMemory: true);
        }

        public string ReadAllText(Encoding encoding = null, bool cacheInMemory = false)
        {
            byte[] bytes = ReadAllBytes(cacheInMemory);
            if (bytes == null)
                return null;
            return (encoding ?? Encoding.UTF8).GetString(bytes);
        }

        public Stream OpenRead()
        {
            if (!IsSucceed || string.IsNullOrEmpty(state.RawFilePathResult))
                return null;
            return new FileStream(state.RawFilePathResult, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        public bool Equals(RawAssetHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is RawAssetHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(RawAssetHandle left, RawAssetHandle right) => left.Equals(right);
        public static bool operator !=(RawAssetHandle left, RawAssetHandle right) => !left.Equals(right);
    }

    /// <summary>
    /// 同步场景加载结果句柄：场景资源释放完全由 Unity SceneManager.sceneUnloaded 自动接管，不承担释放职责。
    /// </summary>
    public readonly struct SceneHandle : IEquatable<SceneHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal SceneHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public string Error => IsValid ? state.Error : null;
        public Scene Scene => IsSucceed ? state.SceneResult : default;

        public bool Equals(SceneHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is SceneHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(SceneHandle left, SceneHandle right) => left.Equals(right);
        public static bool operator !=(SceneHandle left, SceneHandle right) => !left.Equals(right);
    }

    // =========================================================================
    // 异步句柄（支持 await / ToUniTask / 协程 / OnCompleted / Progress / Cancel）
    // =========================================================================

    public readonly struct AsyncAssetHandle : IEnumerator, IDisposable, IEquatable<AsyncAssetHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncAssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public UnityEngine.Object Asset => IsSucceed ? state.AssetResult : null;

        public void OnCompleted(Action<AsyncAssetHandle> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncAssetHandle captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncAssetHandle> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncAssetHandle self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncAssetHandle>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncAssetHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncAssetHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncAssetHandle left, AsyncAssetHandle right) => left.Equals(right);
        public static bool operator !=(AsyncAssetHandle left, AsyncAssetHandle right) => !left.Equals(right);
    }

    public readonly struct AsyncAssetHandle<T> : IEnumerator, IDisposable, IEquatable<AsyncAssetHandle<T>> where T : UnityEngine.Object
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncAssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public T Asset => IsSucceed ? state.AssetResult as T : null;

        public void OnCompleted(Action<AsyncAssetHandle<T>> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncAssetHandle<T> captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncAssetHandle<T>> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncAssetHandle<T> self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncAssetHandle<T>>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncAssetHandle<T> other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncAssetHandle<T> other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncAssetHandle<T> left, AsyncAssetHandle<T> right) => left.Equals(right);
        public static bool operator !=(AsyncAssetHandle<T> left, AsyncAssetHandle<T> right) => !left.Equals(right);
    }

    public readonly struct AsyncSubAssetsHandle<T> : IEnumerator, IDisposable, IEquatable<AsyncSubAssetsHandle<T>> where T : UnityEngine.Object
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncSubAssetsHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;

        public IReadOnlyList<T> Assets =>
            IsSucceed ? (state.SubAssetsResult as T[] ?? SubAssetHandleHelper.CastArray<T>(state.SubAssetsResult)) : Array.Empty<T>();

        public bool TryGet(string subAssetName, out T asset)
        {
            asset = null;
            if (!IsSucceed || string.IsNullOrEmpty(subAssetName))
                return false;
            return SubAssetHandleHelper.TryFindByName(state.SubAssetsResult, subAssetName, out asset);
        }

        public void OnCompleted(Action<AsyncSubAssetsHandle<T>> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncSubAssetsHandle<T> captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncSubAssetsHandle<T>> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncSubAssetsHandle<T> self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncSubAssetsHandle<T>>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncSubAssetsHandle<T> other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncSubAssetsHandle<T> other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncSubAssetsHandle<T> left, AsyncSubAssetsHandle<T> right) => left.Equals(right);
        public static bool operator !=(AsyncSubAssetsHandle<T> left, AsyncSubAssetsHandle<T> right) => !left.Equals(right);
    }

    /// <summary>
    /// 异步 Raw 原始文件句柄：若在远端则先下载并校验，就绪后提供本地物理路径及按需/可选缓存读写。
    /// </summary>
    public readonly struct AsyncRawAssetHandle : IEnumerator, IDisposable, IEquatable<AsyncRawAssetHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncRawAssetHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public string FilePath => IsSucceed ? state.RawFilePathResult : null;

        public byte[] ReadAllBytes(bool cacheInMemory = false)
        {
            if (!IsSucceed)
                return null;
            return state.RawBytesReader != null
                ? state.RawBytesReader(cacheInMemory)
                : (!string.IsNullOrEmpty(state.RawFilePathResult) ? File.ReadAllBytes(state.RawFilePathResult) : null);
        }

        public byte[] CacheBytes()
        {
            if (!IsSucceed)
                return null;
            return state.RawBytesCacher != null ? state.RawBytesCacher() : ReadAllBytes(cacheInMemory: true);
        }

        public string ReadAllText(Encoding encoding = null, bool cacheInMemory = false)
        {
            byte[] bytes = ReadAllBytes(cacheInMemory);
            if (bytes == null)
                return null;
            return (encoding ?? Encoding.UTF8).GetString(bytes);
        }

        public Stream OpenRead()
        {
            if (!IsSucceed || string.IsNullOrEmpty(state.RawFilePathResult))
                return null;
            return new FileStream(state.RawFilePathResult, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public void OnCompleted(Action<AsyncRawAssetHandle> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncRawAssetHandle captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncRawAssetHandle> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncRawAssetHandle self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncRawAssetHandle>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        public void Release()
        {
            if (state != null)
                state.Release(generation);
        }

        public void Dispose() => Release();

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncRawAssetHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncRawAssetHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncRawAssetHandle left, AsyncRawAssetHandle right) => left.Equals(right);
        public static bool operator !=(AsyncRawAssetHandle left, AsyncRawAssetHandle right) => !left.Equals(right);
    }

    /// <summary>
    /// 异步预制体实例化句柄：
    /// 加载完成后自动将引用所有权托管给产出的 GameObject（随 Destroy 或 ReleaseInstance 自动归还），
    /// 业务无需手动 Release 此句柄；若在加载完成前 Cancel，则不会产生孤儿物体。
    /// </summary>
    public readonly struct AsyncInstantiateHandle : IEnumerator, IEquatable<AsyncInstantiateHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncInstantiateHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public GameObject Instance => IsSucceed ? state.InstanceResult : null;

        public void OnCompleted(Action<AsyncInstantiateHandle> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncInstantiateHandle captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncInstantiateHandle> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncInstantiateHandle self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncInstantiateHandle>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncInstantiateHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncInstantiateHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncInstantiateHandle left, AsyncInstantiateHandle right) => left.Equals(right);
        public static bool operator !=(AsyncInstantiateHandle left, AsyncInstantiateHandle right) => !left.Equals(right);
    }

    /// <summary>
    /// 强类型组件异步预制体实例化句柄：
    /// 加载完成后自动将引用所有权托管给产出的根 GameObject（随 Destroy(Instance.gameObject) 或 ReleaseInstance 自动归还），
    /// 业务无需手动 Release 此句柄；若在加载完成前 Cancel，则不会产生孤儿物体。
    /// </summary>
    public readonly struct AsyncInstantiateHandle<T> : IEnumerator, IEquatable<AsyncInstantiateHandle<T>> where T : Component
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncInstantiateHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public T Instance => IsSucceed ? state.ComponentResult as T : null;
        public GameObject GameObject => IsSucceed ? state.InstanceResult : null;

        public void OnCompleted(Action<AsyncInstantiateHandle<T>> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncInstantiateHandle<T> captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncInstantiateHandle<T>> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncInstantiateHandle<T> self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncInstantiateHandle<T>>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncInstantiateHandle<T> other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncInstantiateHandle<T> other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncInstantiateHandle<T> left, AsyncInstantiateHandle<T> right) => left.Equals(right);
        public static bool operator !=(AsyncInstantiateHandle<T> left, AsyncInstantiateHandle<T> right) => !left.Equals(right);
    }

    /// <summary>
    /// 异步场景加载句柄：
    /// 仅负责进度查询、AllowSceneActivation 控制与取消加载；
    /// 场景资源释放完全由 Unity SceneManager.sceneUnloaded 回调自动接管。
    /// </summary>
    public readonly struct AsyncSceneHandle : IEnumerator, IEquatable<AsyncSceneHandle>
    {
        internal readonly HandleState state;
        internal readonly int generation;

        internal AsyncSceneHandle(HandleState state, int generation)
        {
            this.state = state;
            this.generation = generation;
        }

        public bool IsValid => state != null && state.IsValid(generation);
        public bool IsDone => IsValid && state.IsDone;
        public bool IsSucceed => IsValid && state.Status == VFSStatus.Succeed;
        public VFSStatus Status => IsValid ? state.Status : VFSStatus.None;
        public float Progress => IsValid ? state.Progress : 0f;
        public string Error => IsValid ? state.Error : null;
        public Scene Scene => IsSucceed ? state.SceneResult : default;

        /// <summary>
        /// 对标 Unity AsyncOperation.allowSceneActivation：
        /// 设为 false 时场景加载至 90% 停住等待；设为 true 后立即激活切换。
        /// </summary>
        public bool AllowSceneActivation
        {
            get => state != null && state.GetAllowSceneActivation(generation);
            set
            {
                if (state != null)
                    state.SetAllowSceneActivation(generation, value);
            }
        }

        public void OnCompleted(Action<AsyncSceneHandle> callback)
        {
            if (callback == null || !IsValid)
                return;
            AsyncSceneHandle captured = this;
            state.SubscribeCompleted(generation, () => callback(captured));
        }

        public async UniTask<AsyncSceneHandle> ToUniTask(CancellationToken ct = default)
        {
            if (!IsValid)
                return this;

            if (ct.CanBeCanceled)
            {
                AsyncSceneHandle self = this;
                using (ct.Register(() => self.Cancel()))
                    await state.WaitForDoneAsync(generation);
            }
            else
            {
                await state.WaitForDoneAsync(generation);
            }

            return this;
        }

        public UniTask<AsyncSceneHandle>.Awaiter GetAwaiter() => ToUniTask().GetAwaiter();

        public void Cancel()
        {
            if (state != null)
                state.Cancel(generation);
        }

        object IEnumerator.Current => null;
        bool IEnumerator.MoveNext() => IsValid && !state.IsDone;
        void IEnumerator.Reset() => throw new NotSupportedException();

        public bool Equals(AsyncSceneHandle other) => ReferenceEquals(state, other.state) && generation == other.generation;
        public override bool Equals(object obj) => obj is AsyncSceneHandle other && Equals(other);
        public override int GetHashCode() => ((state?.GetHashCode() ?? 0) * 397) ^ generation;
        public static bool operator ==(AsyncSceneHandle left, AsyncSceneHandle right) => left.Equals(right);
        public static bool operator !=(AsyncSceneHandle left, AsyncSceneHandle right) => !left.Equals(right);
    }

    internal static class SubAssetHandleHelper
    {
        public static T[] CastArray<T>(UnityEngine.Object[] raw) where T : UnityEngine.Object
        {
            if (raw == null || raw.Length == 0)
                return Array.Empty<T>();

            var list = new List<T>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] is T typed)
                    list.Add(typed);
            }
            return list.ToArray();
        }

        public static bool TryFindByName<T>(UnityEngine.Object[] raw, string name, out T result) where T : UnityEngine.Object
        {
            result = null;
            if (raw == null || raw.Length == 0)
                return false;

            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] is T typed && string.Equals(typed.name, name, StringComparison.Ordinal))
                {
                    result = typed;
                    return true;
                }
            }
            return false;
        }
    }
}
