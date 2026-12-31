using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 运行时资源管理器：
    /// 协调包仓库（VFSPackageStore）与场景加载器（VFSSceneLoader），
    /// 并负责资产级缓存与引用计数、统一共享异步加载管线、单消费者取消隔离及运行时诊断快照。
    /// </summary>
    internal sealed class VFSResourceManager
    {
        private enum AssetLoadMode
        {
            SingleAsset,
            AllSubAssets,
            RawFile
        }

        private sealed class AssetEntry
        {
            public readonly VFSAssetInfo Info;
            public readonly List<VFSPackageEntry> HeldPackages = new List<VFSPackageEntry>();
            public VFSStatus Status = VFSStatus.None;
            public int RefCount;
            public float LoadProgress;
            public UnityEngine.Object LoadedAsset;
            public UnityEngine.Object[] LoadedSubAssets;
            public string RawFilePath;
            public byte[] CachedRawBytes;
            public string Error;
            public bool IsLoading;
            public VFSSharedAsyncGate LoadGate;
            public CancellationTokenSource LoadCts;
            public int ActiveWaiterCount;

            public AssetEntry(VFSAssetInfo info)
            {
                Info = info;
            }
        }

        private readonly VFSManifest manifest;
        private readonly VFSPackageStore packageStore;
        private readonly VFSSceneLoader sceneLoader;
        private readonly Dictionary<string, AssetEntry> assets =
            new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);
        private bool isShutdown;

        /// <summary>
        /// 可选的 0 引用空闲自动卸载延迟（秒）；&lt;= 0 表示关闭自动回收，仅由显式 UnloadUnusedAsync 触发。
        /// </summary>
        public float IdleUnloadDelaySeconds { get; set; }

        public VFSResourceManager(VFSManifest manifest, IFileStorage storage, VFSDownloadManager downloadManager)
        {
            this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            if (storage == null)
                throw new ArgumentNullException(nameof(storage));
            if (downloadManager == null)
                throw new ArgumentNullException(nameof(downloadManager));

            packageStore = new VFSPackageStore(manifest, storage, downloadManager);
            sceneLoader = new VFSSceneLoader(manifest, packageStore);
        }

        /// <summary>
        /// 预加载 vfs_monoscripts 常驻元数据脚本包（体积很小，幂等执行）。
        /// </summary>
        public UniTask LoadMonoScriptsResidentAsync(CancellationToken ct = default)
        {
            return packageStore.LoadMonoScriptsResidentAsync(ct);
        }

        /// <summary>
        /// 加载常驻着色器包（vfs_builtin_shaders / vfs_custom_shaders 及其他非 MonoScript 常驻包），并可选预热变体集合（幂等执行）。
        /// </summary>
        public UniTask LoadResidentShadersAsync(bool warmUpVariants = true, CancellationToken ct = default)
        {
            return packageStore.LoadResidentShadersAsync(warmUpVariants, ct);
        }

        public bool IsLocallyReady(VFSAssetInfo info)
        {
            return !isShutdown && packageStore.IsLocallyReady(info);
        }

        public HashSet<string> GetProtectedPackageFileNames()
        {
            return packageStore.GetProtectedPackageFileNames();
        }

        // =====================================================================
        // 同步加载（不阻塞网络：若任意依赖未在本地，返回 Failed 句柄而非抛异常）
        // =====================================================================

        public AssetHandle LoadAssetSync(VFSAssetInfo info, Type assetType, string subAssetName = null)
        {
            HandleState state = LoadUnityAssetSyncCore(info, assetType ?? typeof(UnityEngine.Object), subAssetName);
            return new AssetHandle(state, state.Generation);
        }

        public AssetHandle<T> LoadAssetSync<T>(VFSAssetInfo info, string subAssetName = null) where T : UnityEngine.Object
        {
            HandleState state = LoadUnityAssetSyncCore(info, typeof(T), subAssetName);
            return new AssetHandle<T>(state, state.Generation);
        }

        public SubAssetsHandle<T> LoadAllSubAssetsSync<T>(VFSAssetInfo info) where T : UnityEngine.Object
        {
            HandleState state = LoadAllSubAssetsSyncCore(info, typeof(T));
            return new SubAssetsHandle<T>(state, state.Generation);
        }

        public RawAssetHandle LoadRawFileSync(VFSAssetInfo info)
        {
            if (isShutdown)
                return FailedRawSync("VFS 已关闭。");
            if (info == null)
                return FailedRawSync("资源元数据为空。");
            if (info.Kind != VFSAssetKind.RawFile)
                return FailedRawSync($"资源 '{info.VfsPath}' 不是 RawFile（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateRawAssetEntry(info);
            if (IsAssetEntryReady(assetEntry, AssetLoadMode.RawFile))
            {
                assetEntry.RefCount++;
                HandleState cached = CreateRawHandleState(assetEntry);
                VFSDiagnosticsTracker.TrackHandle(cached, cached.Generation, VFSHandleOperationKind.LoadRawFile, isAsync: false, info.VfsPath, info.PackageName, "RawFile");
                return new RawAssetHandle(cached, cached.Generation);
            }

            if (!manifest.TryGetPackage(info.PackageName, out VFSPackageInfo pkgInfo))
                return FailedRawSync($"未找到 RawFile 对应的资源包: {info.PackageName}");

            if (!packageStore.TryResolveAndVerifyLocalPackageSync(pkgInfo, $"RawFile '{info.VfsPath}'", out string localPath, out VFSPackageSource source, out string resolveError))
                return FailedRawSync(resolveError);

            VFSPackageEntry pkgEntry = packageStore.GetOrCreatePackageEntry(pkgInfo);
            pkgEntry.LocalFilePath = localPath;
            pkgEntry.Source = source;
            pkgEntry.Status = VFSStatus.Succeed;
            pkgEntry.Error = null;

            AttachHeldPackages(assetEntry, new List<VFSPackageEntry> { pkgEntry });
            assetEntry.RawFilePath = localPath;
            assetEntry.Status = VFSStatus.Succeed;
            assetEntry.LoadProgress = 1f;
            assetEntry.Error = null;
            assetEntry.RefCount++;

            HandleState state = CreateRawHandleState(assetEntry);
            VFSDiagnosticsTracker.TrackHandle(state, state.Generation, VFSHandleOperationKind.LoadRawFile, isAsync: false, info.VfsPath, info.PackageName, "RawFile");
            return new RawAssetHandle(state, state.Generation);
        }

        public SceneHandle LoadSceneSync(VFSAssetInfo info, LoadSceneParameters parameters)
        {
            return sceneLoader.LoadSceneSync(info, parameters);
        }

        public bool TryAcquireCloneLease(string guid, out HandleState state, out int generation)
        {
            state = null;
            generation = 0;
            if (isShutdown || string.IsNullOrEmpty(guid))
                return false;

            if (!manifest.TryGetAssetByGuid(guid, out VFSAssetInfo info) || info.Kind != VFSAssetKind.Asset)
                return false;

            HandleState leased = LoadUnityAssetSyncCore(info, typeof(GameObject), subAssetName: null);
            if (leased.Status != VFSStatus.Succeed)
            {
                leased.Release(leased.Generation);
                return false;
            }

            state = leased;
            generation = leased.Generation;
            return true;
        }

        private HandleState LoadUnityAssetSyncCore(VFSAssetInfo info, Type assetType, string subAssetName)
        {
            if (isShutdown)
                return HandleState.CreateImmediateFailure("VFS 已关闭。");
            if (info == null)
                return HandleState.CreateImmediateFailure("资源元数据为空。");
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateAssetEntry(info, assetType, subAssetName);
            VFSHandleOperationKind opKind = string.IsNullOrEmpty(subAssetName)
                ? VFSHandleOperationKind.LoadAsset
                : VFSHandleOperationKind.LoadSubAsset;
            if (IsAssetEntryReady(assetEntry, AssetLoadMode.SingleAsset))
            {
                assetEntry.RefCount++;
                HandleState cached = HandleState.CreateImmediateAssetSuccess(assetEntry.LoadedAsset, () => ReleaseAssetRef(assetEntry));
                VFSDiagnosticsTracker.TrackHandle(cached, cached.Generation, opKind, isAsync: false, info.VfsPath, info.PackageName, assetType?.Name);
                return cached;
            }

            if (!packageStore.TryLoadPackageChainSync(info.PackageName, out List<VFSPackageEntry> chain, out string error))
                return HandleState.CreateImmediateFailure(error);

            VFSPackageEntry mainPkg = chain[chain.Count - 1];
            try
            {
                UnityEngine.Object obj = LoadObjectFromBundleSync(mainPkg.Bundle, info.UnityAssetPath, assetType, subAssetName);
                if (obj == null)
                {
                    string targetDesc = string.IsNullOrEmpty(subAssetName)
                        ? info.UnityAssetPath
                        : $"{info.UnityAssetPath}[{subAssetName}]";
                    return HandleState.CreateImmediateFailure($"在包 '{mainPkg.Info.PackageName}' 中未找到资产: {targetDesc}");
                }

                AttachHeldPackages(assetEntry, chain);
                assetEntry.LoadedAsset = obj;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.LoadProgress = 1f;
                assetEntry.Error = null;
                assetEntry.RefCount++;
                HandleState created = HandleState.CreateImmediateAssetSuccess(obj, () => ReleaseAssetRef(assetEntry));
                VFSDiagnosticsTracker.TrackHandle(created, created.Generation, opKind, isAsync: false, info.VfsPath, info.PackageName, assetType?.Name);
                return created;
            }
            catch (Exception ex)
            {
                return HandleState.CreateImmediateFailure($"同步加载资产失败: {ex.Message}");
            }
        }

        private HandleState LoadAllSubAssetsSyncCore(VFSAssetInfo info, Type assetType)
        {
            if (isShutdown)
                return HandleState.CreateImmediateFailure("VFS 已关闭。");
            if (info == null)
                return HandleState.CreateImmediateFailure("资源元数据为空。");
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateAllSubAssetsEntry(info, assetType);
            if (IsAssetEntryReady(assetEntry, AssetLoadMode.AllSubAssets))
            {
                assetEntry.RefCount++;
                HandleState cached = HandleState.CreateImmediateSubAssetsSuccess(assetEntry.LoadedSubAssets, () => ReleaseAssetRef(assetEntry));
                VFSDiagnosticsTracker.TrackHandle(cached, cached.Generation, VFSHandleOperationKind.LoadAllSubAssets, isAsync: false, info.VfsPath, info.PackageName, assetType?.Name);
                return cached;
            }

            if (!packageStore.TryLoadPackageChainSync(info.PackageName, out List<VFSPackageEntry> chain, out string error))
                return HandleState.CreateImmediateFailure(error);

            VFSPackageEntry mainPkg = chain[chain.Count - 1];
            try
            {
                UnityEngine.Object[] raw = mainPkg.Bundle.LoadAssetWithSubAssets(info.UnityAssetPath, assetType);
                UnityEngine.Object[] matched = FilterMatchingSubAssets(raw, assetType);
                if (matched.Length == 0)
                    return HandleState.CreateImmediateFailure($"在包 '{mainPkg.Info.PackageName}' 中未找到类型为 {assetType.Name} 的子资产: {info.UnityAssetPath}");

                AttachHeldPackages(assetEntry, chain);
                assetEntry.LoadedSubAssets = matched;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.LoadProgress = 1f;
                assetEntry.Error = null;
                assetEntry.RefCount++;
                HandleState created = HandleState.CreateImmediateSubAssetsSuccess(matched, () => ReleaseAssetRef(assetEntry));
                VFSDiagnosticsTracker.TrackHandle(created, created.Generation, VFSHandleOperationKind.LoadAllSubAssets, isAsync: false, info.VfsPath, info.PackageName, assetType?.Name);
                return created;
            }
            catch (Exception ex)
            {
                return HandleState.CreateImmediateFailure($"同步加载子资产集合失败: {ex.Message}");
            }
        }

        // =====================================================================
        // 异步加载（统一共享管线：多消费者共享任务与进度 + 单消费者取消隔离）
        // =====================================================================

        public AsyncAssetHandle LoadAssetAsync(VFSAssetInfo info, Type assetType, string subAssetName = null)
        {
            HandleState state = StartAssetLoadAsync(
                info,
                AssetLoadMode.SingleAsset,
                assetType ?? typeof(UnityEngine.Object),
                subAssetName);
            return new AsyncAssetHandle(state, state.Generation);
        }

        public AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetInfo info, string subAssetName = null) where T : UnityEngine.Object
        {
            HandleState state = StartAssetLoadAsync(info, AssetLoadMode.SingleAsset, typeof(T), subAssetName);
            return new AsyncAssetHandle<T>(state, state.Generation);
        }

        public AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetInfo info) where T : UnityEngine.Object
        {
            HandleState state = StartAssetLoadAsync(info, AssetLoadMode.AllSubAssets, typeof(T), subAssetName: null);
            return new AsyncSubAssetsHandle<T>(state, state.Generation);
        }

        public AsyncRawAssetHandle LoadRawFileAsync(VFSAssetInfo info)
        {
            HandleState state = StartAssetLoadAsync(info, AssetLoadMode.RawFile, assetType: null, subAssetName: null);
            return new AsyncRawAssetHandle(state, state.Generation);
        }

        public AsyncSceneHandle LoadSceneAsync(VFSAssetInfo info, LoadSceneParameters parameters, bool allowSceneActivation)
        {
            return sceneLoader.LoadSceneAsync(info, parameters, allowSceneActivation);
        }

        private HandleState StartAssetLoadAsync(VFSAssetInfo info, AssetLoadMode mode, Type assetType, string subAssetName)
        {
            if (isShutdown)
                return HandleState.CreateImmediateFailure("VFS 已关闭。");
            if (info == null)
                return HandleState.CreateImmediateFailure("资源元数据为空。");

            VFSAssetKind expectedKind = mode == AssetLoadMode.RawFile ? VFSAssetKind.RawFile : VFSAssetKind.Asset;
            if (info.Kind != expectedKind)
            {
                string expectedName = expectedKind == VFSAssetKind.RawFile ? "RawFile" : "普通资产";
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是{expectedName}（实际为 {info.Kind}）。");
            }

            AssetEntry assetEntry = mode switch
            {
                AssetLoadMode.SingleAsset => GetOrCreateAssetEntry(info, assetType, subAssetName),
                AssetLoadMode.AllSubAssets => GetOrCreateAllSubAssetsEntry(info, assetType),
                AssetLoadMode.RawFile => GetOrCreateRawAssetEntry(info),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };

            assetEntry.RefCount++;

            VFSHandleOperationKind opKind = mode switch
            {
                AssetLoadMode.RawFile => VFSHandleOperationKind.LoadRawFile,
                AssetLoadMode.AllSubAssets => VFSHandleOperationKind.LoadAllSubAssets,
                _ => string.IsNullOrEmpty(subAssetName) ? VFSHandleOperationKind.LoadAsset : VFSHandleOperationKind.LoadSubAsset
            };
            string targetTypeName = mode == AssetLoadMode.RawFile ? "RawFile" : assetType?.Name;

            if (IsAssetEntryReady(assetEntry, mode))
            {
                HandleState cached = CreateImmediateSuccessState(assetEntry, mode);
                VFSDiagnosticsTracker.TrackHandle(cached, cached.Generation, opKind, isAsync: true, info.VfsPath, info.PackageName, targetTypeName);
                return cached;
            }

            // consumerCts 严格由 AwaitAssetForConsumerAsync 的 finally 唯一负责 Dispose：
            // - Cancel() 后未调用 Release() 也能立即回收 CTS；
            // - 正常加载完成后 CTS 立即释放，无需随句柄长期驻留；
            // - 后续调用 Release() 或重复 Cancel() 均通过 ctsDisposed 守卫避免 ObjectDisposedException。
            var consumerCts = new CancellationTokenSource();
            bool ctsDisposed = false;
            bool refReleased = false;

            void CancelConsumer()
            {
                if (!ctsDisposed && !consumerCts.IsCancellationRequested)
                    consumerCts.Cancel();
            }

            void DisposeConsumerCts()
            {
                if (ctsDisposed)
                    return;
                ctsDisposed = true;
                consumerCts.Dispose();
            }

            void ReleaseOnce()
            {
                if (refReleased)
                    return;
                refReleased = true;
                ReleaseAssetRef(assetEntry);
            }

            HandleState state = HandleState.Rent(
                releaseCallback: () =>
                {
                    CancelConsumer();
                    ReleaseOnce();
                },
                cancelCallback: () =>
                {
                    CancelConsumer();
                    ReleaseOnce();
                },
                progressCallback: () => assetEntry.LoadProgress);

            int gen = state.Generation;
            VFSDiagnosticsTracker.TrackHandle(state, gen, opKind, isAsync: true, info.VfsPath, info.PackageName, targetTypeName);
            AwaitAssetForConsumerAsync(
                info,
                mode,
                assetType,
                subAssetName,
                assetEntry,
                state,
                gen,
                consumerCts.Token,
                ReleaseOnce,
                DisposeConsumerCts).Forget();
            return state;
        }

        private async UniTaskVoid AwaitAssetForConsumerAsync(
            VFSAssetInfo info,
            AssetLoadMode mode,
            Type assetType,
            string subAssetName,
            AssetEntry assetEntry,
            HandleState state,
            int gen,
            CancellationToken consumerCt,
            Action releaseOnce,
            Action disposeConsumerCts)
        {
            bool trackedWaiter = false;
            try
            {
                if (!assetEntry.IsLoading && !IsAssetEntryReady(assetEntry, mode))
                {
                    assetEntry.IsLoading = true;
                    assetEntry.Status = VFSStatus.Loading;
                    assetEntry.LoadProgress = 0f;
                    assetEntry.LoadGate = new VFSSharedAsyncGate();
                    var sharedCts = new CancellationTokenSource();
                    assetEntry.LoadCts = sharedCts;
                    RunSharedAssetLoadAsync(info, mode, assetType, subAssetName, assetEntry, assetEntry.LoadGate, sharedCts).Forget();
                }

                VFSSharedAsyncGate gate = assetEntry.LoadGate;
                if (assetEntry.IsLoading && gate != null)
                {
                    assetEntry.ActiveWaiterCount++;
                    trackedWaiter = true;
                    await gate.WaitAsync(consumerCt);
                }

                consumerCt.ThrowIfCancellationRequested();
                if (!state.IsValid(gen))
                {
                    releaseOnce();
                    return;
                }

                if (IsAssetEntryReady(assetEntry, mode))
                {
                    assetEntry.LoadProgress = 1f;
                    MarkHandleSucceeded(state, assetEntry, mode);
                }
                else
                {
                    releaseOnce();
                    state.MarkFailed(assetEntry.Error ?? GetDefaultLoadError(info, mode));
                }
            }
            catch (OperationCanceledException)
            {
                releaseOnce();
                if (state.IsValid(gen))
                    state.MarkCanceled();
            }
            catch (Exception ex)
            {
                releaseOnce();
                if (state.IsValid(gen))
                    state.MarkFailed(ex.Message);
            }
            finally
            {
                if (trackedWaiter)
                    DecrementAssetWaiter(assetEntry);
                disposeConsumerCts();
            }
        }

        private async UniTaskVoid RunSharedAssetLoadAsync(
            VFSAssetInfo info,
            AssetLoadMode mode,
            Type assetType,
            string subAssetName,
            AssetEntry assetEntry,
            VFSSharedAsyncGate gate,
            CancellationTokenSource sharedCts)
        {
            CancellationToken sharedCt = sharedCts.Token;
            var pinnedEntries = new List<VFSPackageEntry>();
            bool ownershipTransferred = false;
            try
            {
                List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(info.PackageName, includeSelf: true);
                if (depInfos.Count == 0)
                {
                    string missingDesc = mode == AssetLoadMode.RawFile ? "RawFile 资源包" : "资源包";
                    throw new KeyNotFoundException($"清单中未找到{missingDesc}: {info.PackageName}");
                }

                float depProgressWeight = mode == AssetLoadMode.RawFile ? 0.95f : 0.75f;
                pinnedEntries.Capacity = depInfos.Count;
                for (int i = 0; i < depInfos.Count; i++)
                {
                    sharedCt.ThrowIfCancellationRequested();
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");

                    VFSPackageEntry pkg = packageStore.GetOrCreatePackageEntry(depInfos[i]);
                    await packageStore.EnsurePackageLoadedAsync(pkg, sharedCt);
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");

                    // 立即临时钉住已加载完成的依赖包，防止后续依赖下载/加载期间触发 UnloadUnusedAsync 将其提前卸载
                    packageStore.AddPackageRef(pkg);
                    pinnedEntries.Add(pkg);
                    assetEntry.LoadProgress = depProgressWeight * (i + 1) / depInfos.Count;
                }

                sharedCt.ThrowIfCancellationRequested();
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                VFSPackageEntry mainPkg = pinnedEntries[pinnedEntries.Count - 1];
                await LoadPayloadFromMainPackageAsync(info, mode, assetType, subAssetName, assetEntry, mainPkg);

                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                TransferOrReleasePinnedPackages(assetEntry, pinnedEntries);
                ownershipTransferred = true;

                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.LoadProgress = 1f;
                assetEntry.Error = null;
            }
            catch (Exception ex)
            {
                // 守卫：防止并发同步加载已将 assetEntry 置为 Succeed 后被异步迟到的失败/取消覆写
                if (!IsAssetEntryReady(assetEntry, mode))
                {
                    assetEntry.Status = VFSStatus.Failed;
                    assetEntry.Error = ex.Message;
                }
            }
            finally
            {
                if (!ownershipTransferred)
                    packageStore.ReleasePinnedPackages(pinnedEntries);
                assetEntry.IsLoading = false;
                if (ReferenceEquals(assetEntry.LoadCts, sharedCts))
                    assetEntry.LoadCts = null;
                sharedCts.Dispose();
                gate.Complete();
            }
        }

        private async UniTask LoadPayloadFromMainPackageAsync(
            VFSAssetInfo info,
            AssetLoadMode mode,
            Type assetType,
            string subAssetName,
            AssetEntry assetEntry,
            VFSPackageEntry mainPkg)
        {
            if (mode == AssetLoadMode.RawFile)
            {
                assetEntry.RawFilePath = mainPkg.LocalFilePath;
                return;
            }

            if (mode == AssetLoadMode.SingleAsset)
            {
                bool hasSubAsset = !string.IsNullOrEmpty(subAssetName);
                bool isComponentTarget = !hasSubAsset && assetType != null && typeof(Component).IsAssignableFrom(assetType);
                AssetBundleRequest req = hasSubAsset
                    ? mainPkg.Bundle.LoadAssetWithSubAssetsAsync(info.UnityAssetPath, assetType)
                    : isComponentTarget
                        ? mainPkg.Bundle.LoadAssetAsync<GameObject>(info.UnityAssetPath)
                        : mainPkg.Bundle.LoadAssetAsync(info.UnityAssetPath, assetType);
                while (!req.isDone)
                {
                    assetEntry.LoadProgress = 0.75f + req.progress * 0.25f;
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                UnityEngine.Object loaded;
                if (hasSubAsset)
                {
                    loaded = FindMatchingSubAsset(req.allAssets, assetType, subAssetName);
                }
                else if (isComponentTarget)
                {
                    GameObject go = req.asset as GameObject;
                    loaded = go != null ? go.GetComponent(assetType) : null;
                }
                else
                {
                    loaded = req.asset;
                }

                if (loaded == null)
                {
                    string targetDesc = hasSubAsset ? $"{info.UnityAssetPath}[{subAssetName}]" : info.UnityAssetPath;
                    throw new FileNotFoundException($"无法从包 '{mainPkg.Info.PackageName}' 加载资产: {targetDesc}");
                }

                assetEntry.LoadedAsset = loaded;
                return;
            }

            AssetBundleRequest allReq = mainPkg.Bundle.LoadAssetWithSubAssetsAsync(info.UnityAssetPath, assetType);
            while (!allReq.isDone)
            {
                assetEntry.LoadProgress = 0.75f + allReq.progress * 0.25f;
                await UniTask.Yield(PlayerLoopTiming.Update);
            }

            if (isShutdown)
                throw new OperationCanceledException("VFS 已关闭。");

            UnityEngine.Object[] matched = FilterMatchingSubAssets(allReq.allAssets, assetType);
            if (matched.Length == 0)
                throw new FileNotFoundException($"无法从包 '{mainPkg.Info.PackageName}' 加载类型为 {assetType.Name} 的子资产: {info.UnityAssetPath}");

            assetEntry.LoadedSubAssets = matched;
        }

        private static bool IsAssetEntryReady(AssetEntry entry, AssetLoadMode mode)
        {
            if (entry.Status != VFSStatus.Succeed)
                return false;

            return mode switch
            {
                AssetLoadMode.SingleAsset => entry.LoadedAsset != null,
                AssetLoadMode.AllSubAssets => entry.LoadedSubAssets != null,
                AssetLoadMode.RawFile => !string.IsNullOrEmpty(entry.RawFilePath),
                _ => false
            };
        }

        private HandleState CreateImmediateSuccessState(AssetEntry entry, AssetLoadMode mode)
        {
            return mode switch
            {
                AssetLoadMode.SingleAsset => HandleState.CreateImmediateAssetSuccess(entry.LoadedAsset, () => ReleaseAssetRef(entry)),
                AssetLoadMode.AllSubAssets => HandleState.CreateImmediateSubAssetsSuccess(entry.LoadedSubAssets, () => ReleaseAssetRef(entry)),
                AssetLoadMode.RawFile => CreateRawHandleState(entry),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        private void MarkHandleSucceeded(HandleState state, AssetEntry entry, AssetLoadMode mode)
        {
            switch (mode)
            {
                case AssetLoadMode.SingleAsset:
                    state.MarkAssetSucceeded(entry.LoadedAsset);
                    break;
                case AssetLoadMode.AllSubAssets:
                    state.MarkSubAssetsSucceeded(entry.LoadedSubAssets);
                    break;
                case AssetLoadMode.RawFile:
                    state.MarkRawSucceeded(
                        entry.RawFilePath,
                        cache => ReadRawBytesForEntry(entry, cache),
                        () => ReadRawBytesForEntry(entry, cacheInMemory: true));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        private static string GetDefaultLoadError(VFSAssetInfo info, AssetLoadMode mode)
        {
            return mode switch
            {
                AssetLoadMode.RawFile => $"RawFile 加载失败: {info.VfsPath}",
                AssetLoadMode.AllSubAssets => $"子资产集合加载失败: {info.VfsPath}",
                _ => $"资产加载失败: {info.VfsPath}"
            };
        }

        private static void DecrementAssetWaiter(AssetEntry entry)
        {
            if (entry.ActiveWaiterCount > 0)
                entry.ActiveWaiterCount--;

            if (entry.ActiveWaiterCount <= 0 && entry.IsLoading)
            {
                CancellationTokenSource sharedCts = entry.LoadCts;
                if (sharedCts != null && !sharedCts.IsCancellationRequested)
                    sharedCts.Cancel();
            }
        }

        // =====================================================================
        // 引用计数、卸载、空闲自动回收与监控快照
        // =====================================================================

        public async UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets)
        {
            RemoveUnusedAssets();
            int unloaded = packageStore.UnloadZeroRefPackages(minIdleSeconds: 0f, currentTime: Time.realtimeSinceStartup);
            if (unloaded > 0)
                VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Info, "Unload", $"主动卸载回收了 {unloaded} 个零引用资源包");

            if (unloadUnityUnusedAssets)
                await Resources.UnloadUnusedAssets();
        }

        public void TickIdleUnload(float currentRealtimeSeconds)
        {
            if (isShutdown || IdleUnloadDelaySeconds <= 0f)
                return;

            RemoveUnusedAssets();
            int unloaded = packageStore.UnloadZeroRefPackages(IdleUnloadDelaySeconds, currentRealtimeSeconds);
            if (unloaded > 0)
                VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Info, "Unload", $"空闲自动卸载回收了 {unloaded} 个零引用资源包");
        }

        public List<string> CollectLoadedPackageNames() =>
            packageStore.CollectLoadedPackageNames();

        public VFSRuntimeSnapshot CaptureSnapshot(
            string backendName,
            VFSPlayMode playMode,
            bool isFallbackOffline,
            VFSDownloadStateSnapshot downloadSnapshot,
            VFSDiskCoverageSnapshot diskCoverage)
        {
            float now = Time.realtimeSinceStartup;
            var assetSnapshots = new List<VFSAssetSnapshot>(assets.Count);
            var reverseHolders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (AssetEntry asset in assets.Values)
            {
                assetSnapshots.Add(new VFSAssetSnapshot(
                    asset.Info.VfsPath,
                    asset.Info.Guid,
                    asset.Info.Kind,
                    asset.Info.PackageName,
                    asset.Status,
                    asset.RefCount));

                if (asset.HeldPackages.Count > 0)
                {
                    string holderLabel = $"Asset:{asset.Info.VfsPath} (Ref:{asset.RefCount})";
                    for (int i = 0; i < asset.HeldPackages.Count; i++)
                    {
                        string pkgName = asset.HeldPackages[i].Info.PackageName;
                        if (!reverseHolders.TryGetValue(pkgName, out List<string> list))
                        {
                            list = new List<string>();
                            reverseHolders.Add(pkgName, list);
                        }
                        list.Add(holderLabel);
                    }
                }
            }

            sceneLoader.CollectPackageHolders(reverseHolders);

            return new VFSRuntimeSnapshot(
                isInitialized: !isShutdown,
                backendName: backendName,
                playMode: playMode,
                appVersion: manifest.AppVersion,
                manifestVersion: manifest.Version,
                isFallbackOffline: isFallbackOffline,
                idleUnloadDelaySeconds: IdleUnloadDelaySeconds,
                isDiagnosticsActive: VFSDiagnosticsTracker.IsActive,
                hasBaseline: VFSDiagnosticsTracker.HasBaseline,
                packages: packageStore.CaptureSnapshots(reverseHolders, IdleUnloadDelaySeconds, now),
                assets: assetSnapshots,
                scenes: sceneLoader.CaptureSnapshots(),
                handles: VFSDiagnosticsTracker.CaptureHandleSnapshots(now),
                downloads: downloadSnapshot ?? VFSDownloadStateSnapshot.Empty,
                diskCoverage: diskCoverage ?? VFSDiskCoverageSnapshot.Empty,
                recentEvents: VFSDiagnosticsTracker.CaptureRecentEvents());
        }

        public void Shutdown()
        {
            if (isShutdown)
                return;

            isShutdown = true;

            foreach (AssetEntry asset in assets.Values)
            {
                CancellationTokenSource sharedCts = asset.LoadCts;
                if (sharedCts != null && !sharedCts.IsCancellationRequested)
                {
                    try { sharedCts.Cancel(); } catch { }
                }
            }
            assets.Clear();

            sceneLoader.Shutdown();
            packageStore.Shutdown();
        }

        private AssetEntry GetOrCreateAssetEntry(VFSAssetInfo info, Type assetType, string subAssetName)
        {
            string baseKey = string.IsNullOrEmpty(info.Guid) ? info.VfsPath : info.Guid;
            string key = string.IsNullOrEmpty(subAssetName)
                ? $"main|{baseKey}|{assetType?.FullName ?? string.Empty}"
                : $"sub|{baseKey}|{assetType?.FullName ?? string.Empty}|{subAssetName}";
            return GetOrCreateEntryByKey(key, info);
        }

        private AssetEntry GetOrCreateAllSubAssetsEntry(VFSAssetInfo info, Type assetType)
        {
            string baseKey = string.IsNullOrEmpty(info.Guid) ? info.VfsPath : info.Guid;
            string key = $"allsub|{baseKey}|{assetType?.FullName ?? string.Empty}";
            return GetOrCreateEntryByKey(key, info);
        }

        private AssetEntry GetOrCreateRawAssetEntry(VFSAssetInfo info)
        {
            string baseKey = string.IsNullOrEmpty(info.Guid) ? info.VfsPath : info.Guid;
            string key = $"raw|{baseKey}";
            return GetOrCreateEntryByKey(key, info);
        }

        private AssetEntry GetOrCreateEntryByKey(string key, VFSAssetInfo info)
        {
            if (!assets.TryGetValue(key, out AssetEntry entry))
            {
                entry = new AssetEntry(info);
                assets.Add(key, entry);
            }
            else if ((entry.Status == VFSStatus.Failed || entry.Status == VFSStatus.Canceled) && !entry.IsLoading && entry.RefCount <= 0)
            {
                entry.Status = VFSStatus.None;
                entry.LoadProgress = 0f;
                entry.Error = null;
            }
            return entry;
        }

        private HandleState CreateRawHandleState(AssetEntry assetEntry)
        {
            return HandleState.CreateImmediateRawSuccess(
                assetEntry.RawFilePath,
                cache => ReadRawBytesForEntry(assetEntry, cache),
                () => ReadRawBytesForEntry(assetEntry, cacheInMemory: true),
                () => ReleaseAssetRef(assetEntry));
        }

        private static byte[] ReadRawBytesForEntry(AssetEntry entry, bool cacheInMemory)
        {
            if (entry.CachedRawBytes != null)
                return entry.CachedRawBytes;
            if (string.IsNullOrEmpty(entry.RawFilePath) || !File.Exists(entry.RawFilePath))
                return null;

            byte[] bytes = File.ReadAllBytes(entry.RawFilePath);
            if (cacheInMemory)
                entry.CachedRawBytes = bytes;
            return bytes;
        }

        private void AttachHeldPackages(AssetEntry assetEntry, List<VFSPackageEntry> chain)
        {
            if (assetEntry.HeldPackages.Count > 0)
                return;

            for (int i = 0; i < chain.Count; i++)
            {
                packageStore.AddPackageRef(chain[i]);
                assetEntry.HeldPackages.Add(chain[i]);
            }
        }

        private void TransferOrReleasePinnedPackages(AssetEntry assetEntry, List<VFSPackageEntry> pinnedEntries)
        {
            if (assetEntry.HeldPackages.Count == 0)
            {
                // 直接接管临时钉住的包引用计数，避免重复 AddPackageRef
                for (int i = 0; i < pinnedEntries.Count; i++)
                    assetEntry.HeldPackages.Add(pinnedEntries[i]);
            }
            else
            {
                // 若并发同步路径已先附加 HeldPackages，归还本次临时钉住计数
                packageStore.ReleasePinnedPackages(pinnedEntries);
            }
        }

        private static UnityEngine.Object LoadObjectFromBundleSync(
            AssetBundle bundle,
            string assetPath,
            Type assetType,
            string subAssetName)
        {
            if (string.IsNullOrEmpty(subAssetName))
            {
                if (assetType != null && typeof(Component).IsAssignableFrom(assetType))
                {
                    GameObject go = bundle.LoadAsset<GameObject>(assetPath);
                    return go != null ? go.GetComponent(assetType) : null;
                }
                return bundle.LoadAsset(assetPath, assetType);
            }

            UnityEngine.Object[] all = bundle.LoadAssetWithSubAssets(assetPath, assetType);
            return FindMatchingSubAsset(all, assetType, subAssetName);
        }

        private static UnityEngine.Object FindMatchingSubAsset(
            UnityEngine.Object[] candidates,
            Type assetType,
            string subAssetName)
        {
            if (candidates == null || candidates.Length == 0)
                return null;

            for (int i = 0; i < candidates.Length; i++)
            {
                UnityEngine.Object obj = candidates[i];
                if (obj != null &&
                    assetType.IsInstanceOfType(obj) &&
                    string.Equals(obj.name, subAssetName, StringComparison.Ordinal))
                {
                    return obj;
                }
            }
            return null;
        }

        private static UnityEngine.Object[] FilterMatchingSubAssets(UnityEngine.Object[] candidates, Type assetType)
        {
            Type elementType = assetType != null && typeof(UnityEngine.Object).IsAssignableFrom(assetType)
                ? assetType
                : typeof(UnityEngine.Object);

            if (candidates == null || candidates.Length == 0)
                return (UnityEngine.Object[])Array.CreateInstance(elementType, 0);

            var list = new List<UnityEngine.Object>(candidates.Length);
            for (int i = 0; i < candidates.Length; i++)
            {
                UnityEngine.Object obj = candidates[i];
                if (obj != null && elementType.IsInstanceOfType(obj))
                    list.Add(obj);
            }

            var typed = (UnityEngine.Object[])Array.CreateInstance(elementType, list.Count);
            for (int i = 0; i < list.Count; i++)
                typed[i] = list[i];
            return typed;
        }

        private void ReleaseAssetRef(AssetEntry entry)
        {
            if (entry.RefCount > 0)
                entry.RefCount--;
        }

        private void RemoveUnusedAssets()
        {
            List<string> toRemove = null;
            foreach (KeyValuePair<string, AssetEntry> kvp in assets)
            {
                AssetEntry entry = kvp.Value;
                if (entry.RefCount > 0 || entry.IsLoading)
                    continue;

                for (int i = 0; i < entry.HeldPackages.Count; i++)
                    packageStore.ReleasePackageRef(entry.HeldPackages[i]);
                entry.HeldPackages.Clear();
                entry.LoadedAsset = null;
                entry.LoadedSubAssets = null;
                entry.RawFilePath = null;
                entry.CachedRawBytes = null;
                if (toRemove == null)
                    toRemove = new List<string>();
                toRemove.Add(kvp.Key);
            }

            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    assets.Remove(toRemove[i]);
            }
        }

        private static RawAssetHandle FailedRawSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new RawAssetHandle(state, state.Generation);
        }
    }
}
