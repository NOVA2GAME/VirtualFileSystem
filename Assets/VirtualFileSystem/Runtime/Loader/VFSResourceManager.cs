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
    /// 负责 AssetBundle / SceneBundle / RawFile 生命周期、双层引用计数、常驻包管理、
    /// 同步接管本地异步加载、多消费者并发去重与隔离取消、场景自动回收及运行时诊断快照。
    /// </summary>
    internal sealed class VFSResourceManager
    {
        private sealed class PackageEntry
        {
            public readonly VFSPackageInfo Info;
            public VFSStatus Status = VFSStatus.None;
            public int RefCount;
            public float LastZeroRefTime;
            public AssetBundle Bundle;
            public AssetBundleCreateRequest PendingCreateRequest;
            public string LocalFilePath;
            public string Error;
            public VFSSharedAsyncGate LoadGate;
            public CancellationTokenSource LoadCts;
            public int ActiveWaiterCount;
            public bool HasLoadingTask;

            public bool IsReady =>
                Status == VFSStatus.Succeed &&
                (Info.PackageType == VFSPackageType.RawFile ? !string.IsNullOrEmpty(LocalFilePath) : Bundle != null);

            public PackageEntry(VFSPackageInfo info)
            {
                Info = info;
            }
        }

        private sealed class AssetEntry
        {
            public readonly VFSAssetInfo Info;
            public readonly List<PackageEntry> HeldPackages = new List<PackageEntry>();
            public VFSStatus Status = VFSStatus.None;
            public int RefCount;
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

        private sealed class SceneEntry
        {
            public readonly VFSAssetInfo Info;
            public readonly List<PackageEntry> HeldPackages = new List<PackageEntry>();
            public HandleState HandleState;
            public int HandleGeneration;
            public Scene LoadedScene;
            public string SceneName;
            public VFSStatus Status = VFSStatus.Loading;
            public bool IsReleased;

            public SceneEntry(VFSAssetInfo info)
            {
                Info = info;
                SceneName = Path.GetFileNameWithoutExtension(info.UnityAssetPath);
            }
        }

        private readonly VFSManifest manifest;
        private readonly IFileStorage storage;
        private readonly VFSDownloadManager downloadManager;

        private readonly Dictionary<string, PackageEntry> packages =
            new Dictionary<string, PackageEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AssetEntry> assets =
            new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly List<SceneEntry> scenes = new List<SceneEntry>();
        private readonly HashSet<string> loadedResidentPackages =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool warmedUpCustomShaders;
        private bool isShutdown;

        /// <summary>
        /// 可选的 0 引用空闲自动卸载延迟（秒）；&lt;= 0 表示关闭自动回收，仅由显式 UnloadUnusedAsync 触发。
        /// </summary>
        public float IdleUnloadDelaySeconds { get; set; }

        public VFSResourceManager(VFSManifest manifest, IFileStorage storage, VFSDownloadManager downloadManager)
        {
            this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
            this.downloadManager = downloadManager ?? throw new ArgumentNullException(nameof(downloadManager));

            SceneManager.sceneUnloaded += OnUnitySceneUnloaded;
        }

        /// <summary>
        /// 预加载 vfs_monoscripts 常驻元数据脚本包（体积很小，幂等执行）。
        /// </summary>
        public async UniTask LoadMonoScriptsResidentAsync(CancellationToken ct = default)
        {
            if (manifest.TryGetPackage(VFSManifest.MonoScriptsPackageName, out VFSPackageInfo monoPkg) && monoPkg.IsResident)
                await LoadSingleResidentPackageAsync(monoPkg, ct);
        }

        /// <summary>
        /// 加载常驻着色器包（vfs_builtin_shaders / vfs_custom_shaders 及其他非 MonoScript 常驻包），并可选预热变体集合（幂等执行）。
        /// </summary>
        public async UniTask LoadResidentShadersAsync(bool warmUpVariants = true, CancellationToken ct = default)
        {
            List<VFSPackageInfo> residents = manifest.GetResidentPackages();
            for (int i = 0; i < residents.Count; i++)
            {
                VFSPackageInfo pkgInfo = residents[i];
                if (string.Equals(pkgInfo.PackageName, VFSManifest.MonoScriptsPackageName, StringComparison.OrdinalIgnoreCase))
                    continue;

                ct.ThrowIfCancellationRequested();
                PackageEntry entry = await LoadSingleResidentPackageAsync(pkgInfo, ct);

                if (warmUpVariants &&
                    !warmedUpCustomShaders &&
                    entry.Bundle != null &&
                    string.Equals(entry.Info.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase))
                {
                    warmedUpCustomShaders = true;
                    ShaderVariantCollection[] collections = entry.Bundle.LoadAllAssets<ShaderVariantCollection>();
                    for (int c = 0; c < collections.Length; c++)
                    {
                        if (collections[c] != null && !collections[c].isWarmedUp)
                            collections[c].WarmUp();
                    }
                }
            }
        }

        private async UniTask<PackageEntry> LoadSingleResidentPackageAsync(VFSPackageInfo pkgInfo, CancellationToken ct)
        {
            PackageEntry entry = GetOrCreatePackageEntry(pkgInfo);
            if (loadedResidentPackages.Add(pkgInfo.PackageName))
                AddPackageRef(entry);

            await EnsurePackageLoadedAsync(entry, ct);
            return entry;
        }

        public bool IsLocallyReady(VFSAssetInfo info)
        {
            if (isShutdown || info == null)
                return false;

            List<VFSPackageInfo> deps = manifest.GetAllDependencies(info.PackageName, includeSelf: true);
            if (deps.Count == 0)
                return false;

            for (int i = 0; i < deps.Count; i++)
            {
                VFSPackageInfo pkgInfo = deps[i];
                if (packages.TryGetValue(pkgInfo.PackageName, out PackageEntry entry) && entry.IsReady)
                    continue;

                if (!storage.TryResolveLocalPackage(pkgInfo, out _, out _))
                    return false;
            }

            return true;
        }

        public HashSet<string> GetProtectedPackageFileNames()
        {
            var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PackageEntry pkg in packages.Values)
            {
                if (pkg.RefCount > 0 || pkg.HasLoadingTask || pkg.PendingCreateRequest != null)
                    protectedFiles.Add(pkg.Info.FileName);
            }
            return protectedFiles;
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
            if (assetEntry.Status == VFSStatus.Succeed && !string.IsNullOrEmpty(assetEntry.RawFilePath))
            {
                assetEntry.RefCount++;
                HandleState cached = CreateRawHandleState(assetEntry);
                return new RawAssetHandle(cached, cached.Generation);
            }

            if (!manifest.TryGetPackage(info.PackageName, out VFSPackageInfo pkgInfo))
                return FailedRawSync($"未找到 RawFile 对应的资源包: {info.PackageName}");

            if (!storage.TryResolveLocalPackage(pkgInfo, out string localPath, out bool isPersistent))
                return FailedRawSync($"同步加载失败：RawFile '{info.VfsPath}' 尚未下载到本地（同步 API 不阻塞等待网络，请先预下载或使用异步加载）。");

            if (!storage.VerifyLocalPackageSync(pkgInfo, localPath, isPersistent))
                return FailedRawSync($"同步加载失败：RawFile '{info.VfsPath}' 本地文件校验失败。");

            PackageEntry pkgEntry = GetOrCreatePackageEntry(pkgInfo);
            pkgEntry.LocalFilePath = localPath;
            pkgEntry.Status = VFSStatus.Succeed;
            pkgEntry.Error = null;

            AttachHeldPackages(assetEntry, new List<PackageEntry> { pkgEntry });
            assetEntry.RawFilePath = localPath;
            assetEntry.Status = VFSStatus.Succeed;
            assetEntry.Error = null;
            assetEntry.RefCount++;

            HandleState state = CreateRawHandleState(assetEntry);
            return new RawAssetHandle(state, state.Generation);
        }

        public SceneHandle LoadSceneSync(VFSAssetInfo info, LoadSceneParameters parameters)
        {
            if (isShutdown)
                return FailedSceneSync("VFS 已关闭。");
            if (info == null)
                return FailedSceneSync("场景元数据为空。");
            if (info.Kind != VFSAssetKind.Scene)
                return FailedSceneSync($"资源 '{info.VfsPath}' 不是场景（实际为 {info.Kind}）。");

            if (!TryLoadPackageChainSync(info.PackageName, out List<PackageEntry> chain, out string error))
                return FailedSceneSync(error);

            var sceneEntry = new SceneEntry(info);
            for (int i = 0; i < chain.Count; i++)
            {
                AddPackageRef(chain[i]);
                sceneEntry.HeldPackages.Add(chain[i]);
            }

            try
            {
                Scene loadedScene = SceneManager.LoadScene(sceneEntry.SceneName, parameters);
                if (!loadedScene.IsValid())
                {
                    ReleaseSceneEntry(sceneEntry);
                    return FailedSceneSync($"场景同步加载失败: {sceneEntry.SceneName}");
                }

                sceneEntry.LoadedScene = loadedScene;
                sceneEntry.Status = VFSStatus.Succeed;

                HandleState state = HandleState.CreateImmediateSceneSuccess(loadedScene);
                sceneEntry.HandleState = state;
                sceneEntry.HandleGeneration = state.Generation;
                scenes.Add(sceneEntry);
                return new SceneHandle(state, state.Generation);
            }
            catch (Exception ex)
            {
                ReleaseSceneEntry(sceneEntry);
                return FailedSceneSync($"场景同步加载异常: {ex.Message}");
            }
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
            if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedAsset != null)
            {
                assetEntry.RefCount++;
                return HandleState.CreateImmediateAssetSuccess(assetEntry.LoadedAsset, () => ReleaseAssetRef(assetEntry));
            }

            if (!TryLoadPackageChainSync(info.PackageName, out List<PackageEntry> chain, out string error))
                return HandleState.CreateImmediateFailure(error);

            PackageEntry mainPkg = chain[chain.Count - 1];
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
                assetEntry.Error = null;
                assetEntry.RefCount++;
                return HandleState.CreateImmediateAssetSuccess(obj, () => ReleaseAssetRef(assetEntry));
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
            if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedSubAssets != null)
            {
                assetEntry.RefCount++;
                return HandleState.CreateImmediateSubAssetsSuccess(assetEntry.LoadedSubAssets, () => ReleaseAssetRef(assetEntry));
            }

            if (!TryLoadPackageChainSync(info.PackageName, out List<PackageEntry> chain, out string error))
                return HandleState.CreateImmediateFailure(error);

            PackageEntry mainPkg = chain[chain.Count - 1];
            try
            {
                UnityEngine.Object[] raw = mainPkg.Bundle.LoadAssetWithSubAssets(info.UnityAssetPath, assetType);
                UnityEngine.Object[] matched = FilterMatchingSubAssets(raw, assetType);
                if (matched.Length == 0)
                    return HandleState.CreateImmediateFailure($"在包 '{mainPkg.Info.PackageName}' 中未找到类型为 {assetType.Name} 的子资产: {info.UnityAssetPath}");

                AttachHeldPackages(assetEntry, chain);
                assetEntry.LoadedSubAssets = matched;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.Error = null;
                assetEntry.RefCount++;
                return HandleState.CreateImmediateSubAssetsSuccess(matched, () => ReleaseAssetRef(assetEntry));
            }
            catch (Exception ex)
            {
                return HandleState.CreateImmediateFailure($"同步加载子资产集合失败: {ex.Message}");
            }
        }

        // =====================================================================
        // 异步加载（多消费者共享底层任务 + 单消费者独立 Cancel 隔离）
        // =====================================================================

        public AsyncAssetHandle LoadAssetAsync(VFSAssetInfo info, Type assetType, string subAssetName = null)
        {
            HandleState state = StartLoadUnityAssetAsync(info, assetType ?? typeof(UnityEngine.Object), subAssetName);
            return new AsyncAssetHandle(state, state.Generation);
        }

        public AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetInfo info, string subAssetName = null) where T : UnityEngine.Object
        {
            HandleState state = StartLoadUnityAssetAsync(info, typeof(T), subAssetName);
            return new AsyncAssetHandle<T>(state, state.Generation);
        }

        public AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetInfo info) where T : UnityEngine.Object
        {
            HandleState state = StartLoadAllSubAssetsAsync(info, typeof(T));
            return new AsyncSubAssetsHandle<T>(state, state.Generation);
        }

        public AsyncRawAssetHandle LoadRawFileAsync(VFSAssetInfo info)
        {
            if (isShutdown)
                return FailedRawAsync("VFS 已关闭。");
            if (info == null)
                return FailedRawAsync("资源元数据为空。");
            if (info.Kind != VFSAssetKind.RawFile)
                return FailedRawAsync($"资源 '{info.VfsPath}' 不是 RawFile（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateRawAssetEntry(info);
            assetEntry.RefCount++;

            if (assetEntry.Status == VFSStatus.Succeed && !string.IsNullOrEmpty(assetEntry.RawFilePath))
            {
                HandleState cached = CreateRawHandleState(assetEntry);
                return new AsyncRawAssetHandle(cached, cached.Generation);
            }

            var consumerCts = new CancellationTokenSource();
            bool refReleased = false;
            void ReleaseOnce()
            {
                if (refReleased)
                    return;
                refReleased = true;
                ReleaseAssetRef(assetEntry);
            }

            float progress = 0f;
            HandleState state = HandleState.Rent(
                releaseCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    consumerCts.Dispose();
                    ReleaseOnce();
                },
                cancelCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    ReleaseOnce();
                },
                progressCallback: () => progress);

            int gen = state.Generation;
            AwaitRawAssetForConsumerAsync(info, assetEntry, state, gen, p => progress = p, consumerCts.Token).Forget();
            return new AsyncRawAssetHandle(state, gen);
        }

        public AsyncSceneHandle LoadSceneAsync(VFSAssetInfo info, LoadSceneParameters parameters, bool allowSceneActivation)
        {
            if (isShutdown)
                return FailedSceneAsync("VFS 已关闭。");
            if (info == null)
                return FailedSceneAsync("场景元数据为空。");
            if (info.Kind != VFSAssetKind.Scene)
                return FailedSceneAsync($"资源 '{info.VfsPath}' 不是场景（实际为 {info.Kind}）。");

            var sceneEntry = new SceneEntry(info);
            var cts = new CancellationTokenSource();
            float progress = 0f;
            AsyncOperation unitySceneOp = null;
            bool allowActivation = allowSceneActivation;
            bool cancelRequested = false;

            HandleState state = HandleState.Rent(
                releaseCallback: null,
                cancelCallback: () =>
                {
                    cancelRequested = true;
                    if (!cts.IsCancellationRequested)
                        cts.Cancel();
                    // 若已进入 Additive 场景加载且处于挂起态，必须放行激活再立即卸载，防止卡死 Unity 异步场景队列
                    if (unitySceneOp != null && parameters.loadSceneMode == LoadSceneMode.Additive)
                        unitySceneOp.allowSceneActivation = true;
                },
                progressCallback: () => progress,
                allowSceneActivationCallback: value =>
                {
                    allowActivation = value;
                    if (unitySceneOp != null && !cancelRequested)
                        unitySceneOp.allowSceneActivation = value;
                },
                initialAllowSceneActivation: allowSceneActivation,
                returnToPool: false);

            int gen = state.Generation;
            sceneEntry.HandleState = state;
            sceneEntry.HandleGeneration = gen;
            scenes.Add(sceneEntry);

            LoadSceneInternalAsync(
                sceneEntry,
                parameters,
                () => allowActivation,
                () => cancelRequested,
                op => unitySceneOp = op,
                p => progress = p,
                cts).Forget();

            return new AsyncSceneHandle(state, gen);
        }

        private HandleState StartLoadUnityAssetAsync(VFSAssetInfo info, Type assetType, string subAssetName)
        {
            if (isShutdown)
                return HandleState.CreateImmediateFailure("VFS 已关闭。");
            if (info == null)
                return HandleState.CreateImmediateFailure("资源元数据为空。");
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateAssetEntry(info, assetType, subAssetName);
            assetEntry.RefCount++;

            if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedAsset != null)
                return HandleState.CreateImmediateAssetSuccess(assetEntry.LoadedAsset, () => ReleaseAssetRef(assetEntry));

            var consumerCts = new CancellationTokenSource();
            bool refReleased = false;
            void ReleaseOnce()
            {
                if (refReleased)
                    return;
                refReleased = true;
                ReleaseAssetRef(assetEntry);
            }

            float progress = 0f;
            HandleState state = HandleState.Rent(
                releaseCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    consumerCts.Dispose();
                    ReleaseOnce();
                },
                cancelCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    ReleaseOnce();
                },
                progressCallback: () => progress);

            int gen = state.Generation;
            AwaitSingleAssetForConsumerAsync(info, assetType, subAssetName, assetEntry, state, gen, p => progress = p, consumerCts.Token).Forget();
            return state;
        }

        private HandleState StartLoadAllSubAssetsAsync(VFSAssetInfo info, Type assetType)
        {
            if (isShutdown)
                return HandleState.CreateImmediateFailure("VFS 已关闭。");
            if (info == null)
                return HandleState.CreateImmediateFailure("资源元数据为空。");
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            AssetEntry assetEntry = GetOrCreateAllSubAssetsEntry(info, assetType);
            assetEntry.RefCount++;

            if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedSubAssets != null)
                return HandleState.CreateImmediateSubAssetsSuccess(assetEntry.LoadedSubAssets, () => ReleaseAssetRef(assetEntry));

            var consumerCts = new CancellationTokenSource();
            bool refReleased = false;
            void ReleaseOnce()
            {
                if (refReleased)
                    return;
                refReleased = true;
                ReleaseAssetRef(assetEntry);
            }

            float progress = 0f;
            HandleState state = HandleState.Rent(
                releaseCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    consumerCts.Dispose();
                    ReleaseOnce();
                },
                cancelCallback: () =>
                {
                    if (!consumerCts.IsCancellationRequested)
                        consumerCts.Cancel();
                    ReleaseOnce();
                },
                progressCallback: () => progress);

            int gen = state.Generation;
            AwaitAllSubAssetsForConsumerAsync(info, assetType, assetEntry, state, gen, p => progress = p, consumerCts.Token).Forget();
            return state;
        }

        private async UniTaskVoid AwaitSingleAssetForConsumerAsync(
            VFSAssetInfo info,
            Type assetType,
            string subAssetName,
            AssetEntry assetEntry,
            HandleState state,
            int gen,
            Action<float> setProgress,
            CancellationToken consumerCt)
        {
            bool trackedWaiter = false;
            try
            {
                if (!assetEntry.IsLoading && !(assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedAsset != null))
                {
                    assetEntry.IsLoading = true;
                    assetEntry.Status = VFSStatus.Loading;
                    assetEntry.LoadGate = new VFSSharedAsyncGate();
                    assetEntry.LoadCts?.Dispose();
                    assetEntry.LoadCts = new CancellationTokenSource();
                    LoadSingleAssetSharedAsync(info, assetType, subAssetName, assetEntry, assetEntry.LoadGate, assetEntry.LoadCts.Token, setProgress).Forget();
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
                    return;

                if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedAsset != null)
                {
                    setProgress(1f);
                    state.MarkAssetSucceeded(assetEntry.LoadedAsset);
                }
                else
                {
                    state.MarkFailed(assetEntry.Error ?? $"资产加载失败: {info.VfsPath}");
                }
            }
            catch (OperationCanceledException)
            {
                if (state.IsValid(gen))
                    state.MarkCanceled();
            }
            catch (Exception ex)
            {
                if (state.IsValid(gen))
                    state.MarkFailed(ex.Message);
            }
            finally
            {
                if (trackedWaiter)
                    DecrementAssetWaiter(assetEntry);
            }
        }

        private async UniTaskVoid LoadSingleAssetSharedAsync(
            VFSAssetInfo info,
            Type assetType,
            string subAssetName,
            AssetEntry assetEntry,
            VFSSharedAsyncGate gate,
            CancellationToken sharedCt,
            Action<float> setProgress)
        {
            try
            {
                List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(info.PackageName, includeSelf: true);
                if (depInfos.Count == 0)
                    throw new KeyNotFoundException($"清单中未找到资源包: {info.PackageName}");

                var pkgEntries = new List<PackageEntry>(depInfos.Count);
                for (int i = 0; i < depInfos.Count; i++)
                {
                    sharedCt.ThrowIfCancellationRequested();
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");
                    PackageEntry pkg = GetOrCreatePackageEntry(depInfos[i]);
                    await EnsurePackageLoadedAsync(pkg, sharedCt);
                    pkgEntries.Add(pkg);
                    setProgress(0.75f * (i + 1) / depInfos.Count);
                }

                sharedCt.ThrowIfCancellationRequested();
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                AttachHeldPackages(assetEntry, pkgEntries);

                PackageEntry mainPkg = pkgEntries[pkgEntries.Count - 1];
                bool hasSubAsset = !string.IsNullOrEmpty(subAssetName);
                AssetBundleRequest req = hasSubAsset
                    ? mainPkg.Bundle.LoadAssetWithSubAssetsAsync(info.UnityAssetPath, assetType)
                    : mainPkg.Bundle.LoadAssetAsync(info.UnityAssetPath, assetType);
                while (!req.isDone)
                {
                    setProgress(0.75f + req.progress * 0.25f);
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                UnityEngine.Object loaded = hasSubAsset
                    ? FindMatchingSubAsset(req.allAssets, assetType, subAssetName)
                    : req.asset;

                if (loaded == null)
                {
                    string targetDesc = hasSubAsset ? $"{info.UnityAssetPath}[{subAssetName}]" : info.UnityAssetPath;
                    throw new FileNotFoundException($"无法从包 '{mainPkg.Info.PackageName}' 加载资产: {targetDesc}");
                }

                assetEntry.LoadedAsset = loaded;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.Error = null;
            }
            catch (Exception ex)
            {
                assetEntry.Status = VFSStatus.Failed;
                assetEntry.Error = ex.Message;
            }
            finally
            {
                assetEntry.IsLoading = false;
                gate.Complete();
            }
        }

        private async UniTaskVoid AwaitAllSubAssetsForConsumerAsync(
            VFSAssetInfo info,
            Type assetType,
            AssetEntry assetEntry,
            HandleState state,
            int gen,
            Action<float> setProgress,
            CancellationToken consumerCt)
        {
            bool trackedWaiter = false;
            try
            {
                if (!assetEntry.IsLoading && !(assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedSubAssets != null))
                {
                    assetEntry.IsLoading = true;
                    assetEntry.Status = VFSStatus.Loading;
                    assetEntry.LoadGate = new VFSSharedAsyncGate();
                    assetEntry.LoadCts?.Dispose();
                    assetEntry.LoadCts = new CancellationTokenSource();
                    LoadAllSubAssetsSharedAsync(info, assetType, assetEntry, assetEntry.LoadGate, assetEntry.LoadCts.Token, setProgress).Forget();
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
                    return;

                if (assetEntry.Status == VFSStatus.Succeed && assetEntry.LoadedSubAssets != null)
                {
                    setProgress(1f);
                    state.MarkSubAssetsSucceeded(assetEntry.LoadedSubAssets);
                }
                else
                {
                    state.MarkFailed(assetEntry.Error ?? $"子资产集合加载失败: {info.VfsPath}");
                }
            }
            catch (OperationCanceledException)
            {
                if (state.IsValid(gen))
                    state.MarkCanceled();
            }
            catch (Exception ex)
            {
                if (state.IsValid(gen))
                    state.MarkFailed(ex.Message);
            }
            finally
            {
                if (trackedWaiter)
                    DecrementAssetWaiter(assetEntry);
            }
        }

        private async UniTaskVoid LoadAllSubAssetsSharedAsync(
            VFSAssetInfo info,
            Type assetType,
            AssetEntry assetEntry,
            VFSSharedAsyncGate gate,
            CancellationToken sharedCt,
            Action<float> setProgress)
        {
            try
            {
                List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(info.PackageName, includeSelf: true);
                if (depInfos.Count == 0)
                    throw new KeyNotFoundException($"清单中未找到资源包: {info.PackageName}");

                var pkgEntries = new List<PackageEntry>(depInfos.Count);
                for (int i = 0; i < depInfos.Count; i++)
                {
                    sharedCt.ThrowIfCancellationRequested();
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");
                    PackageEntry pkg = GetOrCreatePackageEntry(depInfos[i]);
                    await EnsurePackageLoadedAsync(pkg, sharedCt);
                    pkgEntries.Add(pkg);
                    setProgress(0.75f * (i + 1) / depInfos.Count);
                }

                sharedCt.ThrowIfCancellationRequested();
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                AttachHeldPackages(assetEntry, pkgEntries);

                PackageEntry mainPkg = pkgEntries[pkgEntries.Count - 1];
                AssetBundleRequest req = mainPkg.Bundle.LoadAssetWithSubAssetsAsync(info.UnityAssetPath, assetType);
                while (!req.isDone)
                {
                    setProgress(0.75f + req.progress * 0.25f);
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                UnityEngine.Object[] matched = FilterMatchingSubAssets(req.allAssets, assetType);
                if (matched.Length == 0)
                    throw new FileNotFoundException($"无法从包 '{mainPkg.Info.PackageName}' 加载类型为 {assetType.Name} 的子资产: {info.UnityAssetPath}");

                assetEntry.LoadedSubAssets = matched;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.Error = null;
            }
            catch (Exception ex)
            {
                assetEntry.Status = VFSStatus.Failed;
                assetEntry.Error = ex.Message;
            }
            finally
            {
                assetEntry.IsLoading = false;
                gate.Complete();
            }
        }

        private async UniTaskVoid AwaitRawAssetForConsumerAsync(
            VFSAssetInfo info,
            AssetEntry assetEntry,
            HandleState state,
            int gen,
            Action<float> setProgress,
            CancellationToken consumerCt)
        {
            bool trackedWaiter = false;
            try
            {
                if (!assetEntry.IsLoading && !(assetEntry.Status == VFSStatus.Succeed && !string.IsNullOrEmpty(assetEntry.RawFilePath)))
                {
                    assetEntry.IsLoading = true;
                    assetEntry.Status = VFSStatus.Loading;
                    assetEntry.LoadGate = new VFSSharedAsyncGate();
                    assetEntry.LoadCts?.Dispose();
                    assetEntry.LoadCts = new CancellationTokenSource();
                    LoadRawSharedAsync(info, assetEntry, assetEntry.LoadGate, assetEntry.LoadCts.Token, setProgress).Forget();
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
                    return;

                if (assetEntry.Status == VFSStatus.Succeed && !string.IsNullOrEmpty(assetEntry.RawFilePath))
                {
                    setProgress(1f);
                    state.MarkRawSucceeded(
                        assetEntry.RawFilePath,
                        cache => ReadRawBytesForEntry(assetEntry, cache),
                        () => ReadRawBytesForEntry(assetEntry, cacheInMemory: true));
                }
                else
                {
                    state.MarkFailed(assetEntry.Error ?? $"RawFile 加载失败: {info.VfsPath}");
                }
            }
            catch (OperationCanceledException)
            {
                if (state.IsValid(gen))
                    state.MarkCanceled();
            }
            catch (Exception ex)
            {
                if (state.IsValid(gen))
                    state.MarkFailed(ex.Message);
            }
            finally
            {
                if (trackedWaiter)
                    DecrementAssetWaiter(assetEntry);
            }
        }

        private async UniTaskVoid LoadRawSharedAsync(
            VFSAssetInfo info,
            AssetEntry assetEntry,
            VFSSharedAsyncGate gate,
            CancellationToken sharedCt,
            Action<float> setProgress)
        {
            try
            {
                if (!manifest.TryGetPackage(info.PackageName, out VFSPackageInfo pkgInfo))
                    throw new KeyNotFoundException($"清单中未找到 RawFile 资源包: {info.PackageName}");

                PackageEntry pkgEntry = GetOrCreatePackageEntry(pkgInfo);
                await EnsurePackageLoadedAsync(pkgEntry, sharedCt);
                setProgress(0.95f);

                sharedCt.ThrowIfCancellationRequested();
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                AttachHeldPackages(assetEntry, new List<PackageEntry> { pkgEntry });
                assetEntry.RawFilePath = pkgEntry.LocalFilePath;
                assetEntry.Status = VFSStatus.Succeed;
                assetEntry.Error = null;
            }
            catch (Exception ex)
            {
                assetEntry.Status = VFSStatus.Failed;
                assetEntry.Error = ex.Message;
            }
            finally
            {
                assetEntry.IsLoading = false;
                gate.Complete();
            }
        }

        private async UniTaskVoid LoadSceneInternalAsync(
            SceneEntry sceneEntry,
            LoadSceneParameters parameters,
            Func<bool> getAllowActivation,
            Func<bool> isCancelRequested,
            Action<AsyncOperation> setUnityOp,
            Action<float> setProgress,
            CancellationTokenSource cts)
        {
            CancellationToken ct = cts.Token;
            try
            {
                List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(sceneEntry.Info.PackageName, includeSelf: true);
                if (depInfos.Count == 0)
                    throw new KeyNotFoundException($"清单中未找到场景包: {sceneEntry.Info.PackageName}");

                var pkgEntries = new List<PackageEntry>(depInfos.Count);
                for (int i = 0; i < depInfos.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    PackageEntry pkg = GetOrCreatePackageEntry(depInfos[i]);
                    await EnsurePackageLoadedAsync(pkg, ct);
                    pkgEntries.Add(pkg);
                    setProgress(0.6f * (i + 1) / depInfos.Count);
                }

                ct.ThrowIfCancellationRequested();
                if (sceneEntry.IsReleased || isCancelRequested())
                {
                    sceneEntry.Status = VFSStatus.Canceled;
                    ReleaseSceneEntry(sceneEntry);
                    return;
                }

                for (int i = 0; i < pkgEntries.Count; i++)
                {
                    AddPackageRef(pkgEntries[i]);
                    sceneEntry.HeldPackages.Add(pkgEntries[i]);
                }

                AsyncOperation op = SceneManager.LoadSceneAsync(sceneEntry.SceneName, parameters);
                if (op == null)
                    throw new InvalidOperationException($"Unity 无法启动场景加载: {sceneEntry.SceneName}");

                setUnityOp(op);
                op.allowSceneActivation = getAllowActivation();

                while (!op.isDone)
                {
                    if (isCancelRequested() && parameters.loadSceneMode == LoadSceneMode.Additive && !op.allowSceneActivation)
                        op.allowSceneActivation = true;
                    else if (!isCancelRequested() && op.allowSceneActivation != getAllowActivation())
                        op.allowSceneActivation = getAllowActivation();

                    setProgress(0.6f + op.progress * 0.4f);
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                Scene loaded = FindNewlyLoadedScene(sceneEntry.SceneName);
                sceneEntry.LoadedScene = loaded;

                if (isCancelRequested())
                {
                    sceneEntry.Status = VFSStatus.Canceled;
                    if (parameters.loadSceneMode == LoadSceneMode.Additive && loaded.IsValid() && loaded.isLoaded)
                    {
                        // Additive 场景取消后立即卸载，由 sceneUnloaded 回调回收包引用计数
                        _ = SceneManager.UnloadSceneAsync(loaded);
                    }
                    else if (!loaded.IsValid())
                    {
                        ReleaseSceneEntry(sceneEntry);
                    }
                    return;
                }

                sceneEntry.Status = VFSStatus.Succeed;
                setProgress(1f);

                if (!sceneEntry.IsReleased && sceneEntry.HandleState.IsValid(sceneEntry.HandleGeneration))
                    sceneEntry.HandleState.MarkSceneSucceeded(loaded);
            }
            catch (OperationCanceledException)
            {
                sceneEntry.Status = VFSStatus.Canceled;
                if (!sceneEntry.IsReleased && sceneEntry.HandleState.IsValid(sceneEntry.HandleGeneration))
                    sceneEntry.HandleState.MarkCanceled();
                ReleaseSceneEntry(sceneEntry);
            }
            catch (Exception ex)
            {
                sceneEntry.Status = VFSStatus.Failed;
                if (!sceneEntry.IsReleased && sceneEntry.HandleState.IsValid(sceneEntry.HandleGeneration))
                    sceneEntry.HandleState.MarkFailed(ex.Message);
                ReleaseSceneEntry(sceneEntry);
            }
            finally
            {
                cts.Dispose();
            }
        }

        private Scene FindNewlyLoadedScene(string sceneName)
        {
            var trackedHandles = new HashSet<int>();
            for (int i = 0; i < scenes.Count; i++)
            {
                if (scenes[i].LoadedScene.IsValid())
                    trackedHandles.Add(scenes[i].LoadedScene.handle);
            }

            for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                Scene candidate = SceneManager.GetSceneAt(i);
                if (candidate.IsValid() &&
                    string.Equals(candidate.name, sceneName, StringComparison.OrdinalIgnoreCase) &&
                    !trackedHandles.Contains(candidate.handle))
                {
                    return candidate;
                }
            }

            return SceneManager.GetSceneByName(sceneName);
        }

        // =====================================================================
        // 包加载核心（同步接管本地异步加载 + 共享异步加载）
        // =====================================================================

        private bool TryLoadPackageChainSync(string mainPackageName, out List<PackageEntry> chain, out string error)
        {
            chain = null;
            List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(mainPackageName, includeSelf: true);
            if (depInfos.Count == 0)
            {
                error = $"清单中未找到资源包: {mainPackageName}";
                return false;
            }

            // 先检查整条依赖链是否全部本地就绪，避免只加载一半后失败
            var localPaths = new string[depInfos.Count];
            var entries = new List<PackageEntry>(depInfos.Count);

            for (int i = 0; i < depInfos.Count; i++)
            {
                PackageEntry pkg = GetOrCreatePackageEntry(depInfos[i]);
                entries.Add(pkg);

                if (pkg.IsReady)
                    continue;

                // Unity 官方支持的同步接管机制：当本地 AssetBundle.LoadFromFileAsync 尚未完成时，
                // 直接访问 AssetBundleCreateRequest.assetBundle 会在主线程阻塞直至加载完成并返回同一句柄，
                // 不会触发重复加载同一 AB 文件的冲突报错。
                if (pkg.PendingCreateRequest != null)
                    continue;

                if (!storage.TryResolveLocalPackage(pkg.Info, out string localPath, out bool isPersistent))
                {
                    error = $"同步加载失败：资源包 '{pkg.Info.PackageName}' 尚未下载到本地（同步 API 不阻塞等待网络，请先预下载或改用异步 API）。";
                    return false;
                }

                if (!storage.VerifyLocalPackageSync(pkg.Info, localPath, isPersistent))
                {
                    error = $"同步加载失败：资源包 '{pkg.Info.PackageName}' 本地校验失败。";
                    return false;
                }

                localPaths[i] = localPath;
            }

            // 全部本地就绪，依次同步加载（或同步接管在途本地异步请求）
            for (int i = 0; i < entries.Count; i++)
            {
                PackageEntry pkg = entries[i];
                if (pkg.IsReady)
                    continue;

                if (pkg.PendingCreateRequest != null)
                {
                    // Unity 官方支持的同步接管：直接读取 PendingCreateRequest.assetBundle 同步完成当前本地异步加载
                    AssetBundle ab = pkg.PendingCreateRequest.assetBundle;
                    pkg.PendingCreateRequest = null;
                    if (ab == null)
                    {
                        pkg.Status = VFSStatus.Failed;
                        error = $"同步接管 AssetBundle 失败: {pkg.Info.PackageName}";
                        return false;
                    }
                    pkg.Bundle = ab;
                    pkg.Status = VFSStatus.Succeed;
                    continue;
                }

                if (pkg.Info.PackageType == VFSPackageType.RawFile)
                {
                    pkg.LocalFilePath = localPaths[i];
                    pkg.Status = VFSStatus.Succeed;
                }
                else
                {
                    AssetBundle ab = AssetBundle.LoadFromFile(localPaths[i]);
                    if (ab == null)
                    {
                        pkg.Status = VFSStatus.Failed;
                        error = $"AssetBundle.LoadFromFile 失败: {localPaths[i]}";
                        return false;
                    }
                    pkg.Bundle = ab;
                    pkg.LocalFilePath = localPaths[i];
                    pkg.Status = VFSStatus.Succeed;
                }
            }

            chain = entries;
            error = null;
            return true;
        }

        private async UniTask EnsurePackageLoadedAsync(PackageEntry pkg, CancellationToken ct)
        {
            if (pkg.IsReady)
                return;

            ct.ThrowIfCancellationRequested();

            if (!pkg.HasLoadingTask)
            {
                pkg.Status = VFSStatus.Loading;
                pkg.HasLoadingTask = true;
                pkg.LoadGate = new VFSSharedAsyncGate();
                pkg.LoadCts?.Dispose();
                pkg.LoadCts = new CancellationTokenSource();
                LoadPackageCoreAsync(pkg, pkg.LoadGate, pkg.LoadCts.Token).Forget();
            }

            VFSSharedAsyncGate gate = pkg.LoadGate;
            pkg.ActiveWaiterCount++;
            try
            {
                if (gate != null)
                    await gate.WaitAsync(ct);
            }
            finally
            {
                pkg.ActiveWaiterCount--;
                if (pkg.ActiveWaiterCount <= 0 && pkg.HasLoadingTask && pkg.LoadCts != null && !pkg.LoadCts.IsCancellationRequested)
                    pkg.LoadCts.Cancel();
            }

            if (pkg.Status != VFSStatus.Succeed)
                throw new InvalidOperationException(pkg.Error ?? $"资源包加载失败: {pkg.Info.PackageName}");
        }

        private async UniTaskVoid LoadPackageCoreAsync(PackageEntry pkg, VFSSharedAsyncGate gate, CancellationToken sharedCt)
        {
            try
            {
                string localPath = await downloadManager.EnsurePackageLocalAsync(pkg.Info, null, sharedCt);
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                if (pkg.IsReady)
                    return;

                if (pkg.Info.PackageType == VFSPackageType.RawFile)
                {
                    pkg.LocalFilePath = localPath;
                    pkg.Status = VFSStatus.Succeed;
                    pkg.Error = null;
                    return;
                }

                AssetBundleCreateRequest req = AssetBundle.LoadFromFileAsync(localPath);
                pkg.PendingCreateRequest = req;
                await req;

                // 若等待期间已被同步加载接管，直接返回
                if (pkg.Status == VFSStatus.Succeed && pkg.Bundle != null)
                {
                    pkg.PendingCreateRequest = null;
                    return;
                }

                AssetBundle ab = req.assetBundle;
                pkg.PendingCreateRequest = null;

                if (isShutdown)
                {
                    if (ab != null)
                        ab.Unload(true);
                    throw new OperationCanceledException("VFS 已关闭。");
                }

                if (ab == null)
                    throw new IOException($"AssetBundle.LoadFromFileAsync 返回空对象: {localPath}");

                pkg.Bundle = ab;
                pkg.LocalFilePath = localPath;
                pkg.Status = VFSStatus.Succeed;
                pkg.Error = null;
            }
            catch (OperationCanceledException)
            {
                pkg.PendingCreateRequest = null;
                pkg.Status = VFSStatus.Canceled;
                pkg.Error = "资源包加载已取消。";
            }
            catch (Exception ex)
            {
                pkg.PendingCreateRequest = null;
                pkg.Status = VFSStatus.Failed;
                pkg.Error = ex.Message;
            }
            finally
            {
                pkg.HasLoadingTask = false;
                gate.Complete();
            }
        }

        private static void DecrementAssetWaiter(AssetEntry entry)
        {
            if (entry.ActiveWaiterCount > 0)
                entry.ActiveWaiterCount--;

            if (entry.ActiveWaiterCount <= 0 && entry.IsLoading && entry.LoadCts != null && !entry.LoadCts.IsCancellationRequested)
                entry.LoadCts.Cancel();
        }

        // =====================================================================
        // 引用计数、卸载、空闲自动回收与监控快照
        // =====================================================================

        public async UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets)
        {
            RemoveUnusedAssets();
            UnloadZeroRefPackages(minIdleSeconds: 0f, currentTime: Time.realtimeSinceStartup);

            if (unloadUnityUnusedAssets)
                await Resources.UnloadUnusedAssets();
        }

        public void TickIdleUnload(float currentRealtimeSeconds)
        {
            if (isShutdown || IdleUnloadDelaySeconds <= 0f)
                return;

            RemoveUnusedAssets();
            UnloadZeroRefPackages(IdleUnloadDelaySeconds, currentRealtimeSeconds);
        }

        public VFSRuntimeSnapshot CaptureSnapshot(string backendName, VFSPlayMode playMode)
        {
            var pkgSnapshots = new List<VFSPackageSnapshot>(packages.Count);
            foreach (PackageEntry pkg in packages.Values)
            {
                pkgSnapshots.Add(new VFSPackageSnapshot(
                    pkg.Info.PackageName,
                    pkg.Info.PackageType,
                    pkg.Status,
                    pkg.RefCount,
                    pkg.Info.Size,
                    pkg.Info.IsResident,
                    pkg.Info.Dependencies));
            }

            var assetSnapshots = new List<VFSAssetSnapshot>(assets.Count);
            foreach (AssetEntry asset in assets.Values)
            {
                assetSnapshots.Add(new VFSAssetSnapshot(
                    asset.Info.VfsPath,
                    asset.Info.Guid,
                    asset.Info.Kind,
                    asset.Info.PackageName,
                    asset.Status,
                    asset.RefCount));
            }

            var sceneSnapshots = new List<VFSSceneSnapshot>(scenes.Count);
            for (int i = 0; i < scenes.Count; i++)
            {
                SceneEntry s = scenes[i];
                sceneSnapshots.Add(new VFSSceneSnapshot(s.Info.VfsPath, s.SceneName, s.Info.PackageName, s.Status));
            }

            return new VFSRuntimeSnapshot(
                isInitialized: !isShutdown,
                backendName: backendName,
                playMode: playMode,
                manifestVersion: manifest.Version,
                packages: pkgSnapshots,
                assets: assetSnapshots,
                scenes: sceneSnapshots);
        }

        public void Shutdown()
        {
            if (isShutdown)
                return;

            isShutdown = true;
            SceneManager.sceneUnloaded -= OnUnitySceneUnloaded;

            for (int i = scenes.Count - 1; i >= 0; i--)
                ReleaseSceneEntry(scenes[i]);
            scenes.Clear();

            assets.Clear();
            loadedResidentPackages.Clear();

            foreach (PackageEntry pkg in packages.Values)
            {
                if (pkg.Bundle != null)
                {
                    pkg.Bundle.Unload(true);
                    pkg.Bundle = null;
                }
                pkg.LocalFilePath = null;
            }
            packages.Clear();
        }

        private PackageEntry GetOrCreatePackageEntry(VFSPackageInfo info)
        {
            if (!packages.TryGetValue(info.PackageName, out PackageEntry entry))
            {
                entry = new PackageEntry(info);
                packages.Add(info.PackageName, entry);
            }
            else if ((entry.Status == VFSStatus.Failed || entry.Status == VFSStatus.Canceled) && !entry.HasLoadingTask)
            {
                entry.Status = VFSStatus.None;
                entry.Error = null;
            }
            return entry;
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

        private void AttachHeldPackages(AssetEntry assetEntry, List<PackageEntry> chain)
        {
            if (assetEntry.HeldPackages.Count > 0)
                return;

            for (int i = 0; i < chain.Count; i++)
            {
                AddPackageRef(chain[i]);
                assetEntry.HeldPackages.Add(chain[i]);
            }
        }

        private static UnityEngine.Object LoadObjectFromBundleSync(
            AssetBundle bundle,
            string assetPath,
            Type assetType,
            string subAssetName)
        {
            if (string.IsNullOrEmpty(subAssetName))
                return bundle.LoadAsset(assetPath, assetType);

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
            if (candidates == null || candidates.Length == 0)
                return Array.Empty<UnityEngine.Object>();

            var list = new List<UnityEngine.Object>(candidates.Length);
            for (int i = 0; i < candidates.Length; i++)
            {
                UnityEngine.Object obj = candidates[i];
                if (obj != null && assetType.IsInstanceOfType(obj))
                    list.Add(obj);
            }
            return list.ToArray();
        }

        private void AddPackageRef(PackageEntry pkg)
        {
            pkg.RefCount++;
            pkg.LastZeroRefTime = 0f;
        }

        private void ReleasePackageRef(PackageEntry pkg)
        {
            if (pkg.RefCount > 0)
                pkg.RefCount--;

            if (pkg.RefCount == 0)
                pkg.LastZeroRefTime = Time.realtimeSinceStartup;
        }

        private void ReleaseAssetRef(AssetEntry entry)
        {
            if (entry.RefCount > 0)
                entry.RefCount--;
        }

        private void ReleaseSceneEntry(SceneEntry entry)
        {
            if (entry == null || entry.IsReleased)
                return;

            entry.IsReleased = true;
            scenes.Remove(entry);

            for (int i = 0; i < entry.HeldPackages.Count; i++)
                ReleasePackageRef(entry.HeldPackages[i]);
            entry.HeldPackages.Clear();
        }

        private void OnUnitySceneUnloaded(Scene unloadedScene)
        {
            for (int i = scenes.Count - 1; i >= 0; i--)
            {
                if (scenes[i].LoadedScene == unloadedScene)
                    ReleaseSceneEntry(scenes[i]);
            }
        }

        private void RemoveUnusedAssets()
        {
            var toRemove = new List<string>();
            foreach (KeyValuePair<string, AssetEntry> kvp in assets)
            {
                AssetEntry entry = kvp.Value;
                if (entry.RefCount > 0 || entry.IsLoading)
                    continue;

                for (int i = 0; i < entry.HeldPackages.Count; i++)
                    ReleasePackageRef(entry.HeldPackages[i]);
                entry.HeldPackages.Clear();
                entry.LoadedAsset = null;
                entry.LoadedSubAssets = null;
                entry.RawFilePath = null;
                entry.CachedRawBytes = null;
                toRemove.Add(kvp.Key);
            }

            for (int i = 0; i < toRemove.Count; i++)
                assets.Remove(toRemove[i]);
        }

        private void UnloadZeroRefPackages(float minIdleSeconds, float currentTime)
        {
            var toRemove = new List<string>();
            foreach (KeyValuePair<string, PackageEntry> kvp in packages)
            {
                PackageEntry pkg = kvp.Value;
                if (pkg.Info.IsResident || pkg.RefCount > 0 || pkg.HasLoadingTask || pkg.PendingCreateRequest != null)
                    continue;

                if (minIdleSeconds > 0f && (currentTime - pkg.LastZeroRefTime) < minIdleSeconds)
                    continue;

                if (pkg.Bundle != null)
                {
                    pkg.Bundle.Unload(true);
                    pkg.Bundle = null;
                }
                pkg.LocalFilePath = null;
                toRemove.Add(kvp.Key);
            }

            for (int i = 0; i < toRemove.Count; i++)
                packages.Remove(toRemove[i]);
        }

        private static RawAssetHandle FailedRawSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new RawAssetHandle(state, state.Generation);
        }

        private static AsyncRawAssetHandle FailedRawAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AsyncRawAssetHandle(state, state.Generation);
        }

        private static SceneHandle FailedSceneSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new SceneHandle(state, state.Generation);
        }

        private static AsyncSceneHandle FailedSceneAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new AsyncSceneHandle(state, state.Generation);
        }
    }
}
