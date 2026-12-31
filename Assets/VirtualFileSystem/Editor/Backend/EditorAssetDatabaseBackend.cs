using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// Editor 快速模拟后端（直接从 AssetDatabase 加载，零打包即时迭代）。
    /// 当 VFSEditorSettings.UseRuntimeBundleInEditor 开启时，会自动切换为真实 RuntimeBundleBackend。
    /// </summary>
    internal sealed class EditorAssetDatabaseBackend : IVFSBackend
    {
        private sealed class TrackedAsset
        {
            public readonly VFSAssetInfo Info;
            public int RefCount;
            public byte[] CachedRawBytes;
            public TrackedAsset(VFSAssetInfo info) { Info = info; }
        }

        private sealed class TrackedScene
        {
            public Scene Scene;
            public VFSSceneSnapshot Snapshot;
        }

        private sealed class PendingEditorScene
        {
            public HandleState State;
            public int Generation;
            public AsyncOperation Op;
        }

        private readonly Dictionary<string, TrackedAsset> trackedAssets =
            new Dictionary<string, TrackedAsset>(StringComparer.OrdinalIgnoreCase);
        private readonly List<TrackedScene> trackedScenes = new List<TrackedScene>();
        private readonly List<PendingEditorScene> pendingScenes = new List<PendingEditorScene>();
        private bool isShutdown;

        public string BackendName => "EditorAssetDatabase";
        public VFSManifest Manifest { get; private set; }
        public VFSPlayMode PlayMode { get; private set; }
        public bool IsFallbackOffline => false;

        public UniTask InitializeAsync(VFSInitOptions options, CancellationToken ct)
        {
            PlayMode = options.PlayMode;
            VFSDiskStore.LoadAll();

            var leafNodes = new List<VFSTreeNode>();
            VFSDiskStore.Root.CollectLeafAssets(leafNodes);

            var assets = new List<VFSAssetInfo>(leafNodes.Count);
            for (int i = 0; i < leafNodes.Count; i++)
            {
                VFSTreeNode node = leafNodes[i];
                if (node.IsMissingAsset)
                    continue;

                string vfsPath = node.GetVfsPath();
                if (node.NodeType == VFSNodeType.Scene)
                {
                    assets.Add(new VFSAssetInfo(
                        vfsPath,
                        node.Guid,
                        node.UnityAssetPath,
                        VFSAssetKind.Scene,
                        "editor_assetdatabase"));
                    continue;
                }

                if (node.ExportsUnityAsset)
                {
                    assets.Add(new VFSAssetInfo(
                        vfsPath,
                        node.Guid,
                        node.UnityAssetPath,
                        VFSAssetKind.Asset,
                        "editor_assetdatabase"));
                }

                if (node.ExportsRawFile)
                {
                    assets.Add(new VFSAssetInfo(
                        vfsPath,
                        node.Guid,
                        node.UnityAssetPath,
                        VFSAssetKind.RawFile,
                        "editor_rawfile"));
                }
            }

            Manifest = new VFSManifest("0.0.0_editor", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Array.Empty<VFSPackageInfo>(), assets);
            SceneManager.sceneUnloaded -= OnUnitySceneUnloaded;
            SceneManager.sceneUnloaded += OnUnitySceneUnloaded;
            return UniTask.CompletedTask;
        }

        public UniTask PreloadResidentShadersAsync(bool warmUpVariants, CancellationToken ct) =>
            UniTask.CompletedTask;

        public bool TryResolveAssetByPath(string vfsPath, bool rawFile, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByPath(vfsPath, rawFile, out assetInfo);

        public bool TryResolveAllAssetsByPath(string vfsPath, List<VFSAssetInfo> output) =>
            Manifest.TryGetAllAssetsByPath(vfsPath, output);

        public bool TryResolveAssetByGuid(string guid, bool rawFile, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByGuid(guid, rawFile, out assetInfo);

        public bool TryResolveAnyAssetByGuid(string guid, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByGuid(guid, out assetInfo);

        public bool IsLocallyReady(VFSAssetInfo assetInfo) =>
            assetInfo != null && !string.IsNullOrEmpty(assetInfo.UnityAssetPath);

        public AssetHandle LoadAssetSync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null)
        {
            HandleState state = LoadAssetInternal(assetInfo, assetType ?? typeof(UnityEngine.Object), subAssetName, isAsync: false);
            return new AssetHandle(state, state.Generation);
        }

        public AssetHandle<T> LoadAssetSync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object
        {
            HandleState state = LoadAssetInternal(assetInfo, typeof(T), subAssetName, isAsync: false);
            return new AssetHandle<T>(state, state.Generation);
        }

        public AsyncAssetHandle LoadAssetAsync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null)
        {
            HandleState state = LoadAssetInternal(assetInfo, assetType ?? typeof(UnityEngine.Object), subAssetName, isAsync: true);
            return new AsyncAssetHandle(state, state.Generation);
        }

        public AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object
        {
            HandleState state = LoadAssetInternal(assetInfo, typeof(T), subAssetName, isAsync: true);
            return new AsyncAssetHandle<T>(state, state.Generation);
        }

        public SubAssetsHandle<T> LoadAllSubAssetsSync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object
        {
            HandleState state = LoadAllSubAssetsInternal(assetInfo, typeof(T), isAsync: false);
            return new SubAssetsHandle<T>(state, state.Generation);
        }

        public AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object
        {
            HandleState state = LoadAllSubAssetsInternal(assetInfo, typeof(T), isAsync: true);
            return new AsyncSubAssetsHandle<T>(state, state.Generation);
        }

        public RawAssetHandle LoadRawFileSync(VFSAssetInfo assetInfo)
        {
            HandleState state = LoadRawInternal(assetInfo, isAsync: false);
            return new RawAssetHandle(state, state.Generation);
        }

        public AsyncRawAssetHandle LoadRawFileAsync(VFSAssetInfo assetInfo)
        {
            HandleState state = LoadRawInternal(assetInfo, isAsync: true);
            return new AsyncRawAssetHandle(state, state.Generation);
        }

        public SceneHandle LoadSceneSync(VFSAssetInfo assetInfo, LoadSceneParameters parameters)
        {
            if (assetInfo.Kind != VFSAssetKind.Scene)
            {
                HandleState err = HandleState.CreateImmediateFailure($"资源 '{assetInfo.VfsPath}' 不是场景。", returnToPool: false);
                return new SceneHandle(err, err.Generation);
            }

            Scene scene = EditorSceneManager.LoadSceneInPlayMode(assetInfo.UnityAssetPath, parameters);
            trackedScenes.Add(new TrackedScene
            {
                Scene = scene,
                Snapshot = new VFSSceneSnapshot(assetInfo.VfsPath, scene.name, "editor_assetdatabase", VFSStatus.Succeed)
            });
            HandleState state = HandleState.CreateImmediateSceneSuccess(scene);
            return new SceneHandle(state, state.Generation);
        }

        public AsyncSceneHandle LoadSceneAsync(VFSAssetInfo assetInfo, LoadSceneParameters parameters, bool allowSceneActivation)
        {
            if (assetInfo.Kind != VFSAssetKind.Scene)
            {
                HandleState err = HandleState.CreateImmediateFailure($"资源 '{assetInfo.VfsPath}' 不是场景。", returnToPool: false);
                return new AsyncSceneHandle(err, err.Generation);
            }

            bool allowActivation = allowSceneActivation;
            bool cancelRequested = false;
            AsyncOperation op = null;
            float progress = 0f;

            HandleState state = HandleState.Rent(
                releaseCallback: null,
                cancelCallback: () =>
                {
                    cancelRequested = true;
                    if (op != null && !op.allowSceneActivation)
                    {
                        if (parameters.loadSceneMode == LoadSceneMode.Single)
                        {
                            Debug.LogWarning(
                                $"[VFS] Editor 场景 '{assetInfo.UnityAssetPath}' 已进入 Unity Single 异步加载阶段（不可中止），" +
                                "为避免卡死异步场景队列已放行激活。");
                        }
                        op.allowSceneActivation = true;
                    }
                },
                progressCallback: () => progress,
                allowSceneActivationCallback: value =>
                {
                    allowActivation = value;
                    if (op != null && !cancelRequested)
                        op.allowSceneActivation = value;
                },
                initialAllowSceneActivation: allowSceneActivation,
                returnToPool: false);

            int gen = state.Generation;
            LoadEditorSceneAsync(
                assetInfo,
                parameters,
                state,
                gen,
                () => allowActivation,
                () => cancelRequested,
                o => op = o,
                p => progress = p).Forget();
            return new AsyncSceneHandle(state, gen);
        }

        public bool TryAcquireCloneLease(string guid, out HandleState state, out int generation)
        {
            state = null;
            generation = 0;
            if (Manifest == null || string.IsNullOrEmpty(guid))
                return false;

            if (!Manifest.TryGetAssetByGuid(guid, rawFile: false, out VFSAssetInfo info) || info.Kind != VFSAssetKind.Asset)
                return false;

            HandleState leased = LoadAssetInternal(info, typeof(GameObject), subAssetName: null, isAsync: false);
            if (leased.Status != VFSStatus.Succeed)
            {
                leased.Release(leased.Generation);
                return false;
            }

            state = leased;
            generation = leased.Generation;
            return true;
        }

        public VFSDownloadHandle CreateDownload(IEnumerable<VFSAssetInfo> assets) =>
            new VFSDownloadHandle(new List<VFSPackageInfo>(), (_, __, ___) => UniTask.FromResult(string.Empty));

        public VFSDownloadHandle CreateDownloadAll() =>
            new VFSDownloadHandle(new List<VFSPackageInfo>(), (_, __, ___) => UniTask.FromResult(string.Empty));

        public async UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets)
        {
            var toRemove = new List<string>();
            foreach (KeyValuePair<string, TrackedAsset> kvp in trackedAssets)
            {
                if (kvp.Value.RefCount <= 0)
                {
                    kvp.Value.CachedRawBytes = null;
                    toRemove.Add(kvp.Key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
                trackedAssets.Remove(toRemove[i]);

            if (unloadUnityUnusedAssets)
                await Resources.UnloadUnusedAssets();
        }

        public void TickIdleUnload(float currentTimeSeconds)
        {
        }

        public ulong GetPersistentCacheSizeBytes() => 0UL;
        public UniTask<VFSDiskCoverageSnapshot> RefreshDiskCoverageAsync(CancellationToken ct = default) =>
            UniTask.FromResult(CreateEditorDiskCoverage());
        public UniTask ClearUnusedCacheAsync() => UniTask.CompletedTask;
        public UniTask ClearAllCacheAsync() => UniTask.CompletedTask;

        public VFSRuntimeSnapshot CaptureSnapshot()
        {
            var assetList = new List<VFSAssetSnapshot>(trackedAssets.Count);
            foreach (TrackedAsset tracked in trackedAssets.Values)
            {
                assetList.Add(new VFSAssetSnapshot(
                    tracked.Info.VfsPath,
                    tracked.Info.Guid,
                    tracked.Info.Kind,
                    tracked.Info.PackageName,
                    VFSStatus.Succeed,
                    tracked.RefCount));
            }

            var sceneSnapshots = new List<VFSSceneSnapshot>(trackedScenes.Count);
            for (int i = 0; i < trackedScenes.Count; i++)
                sceneSnapshots.Add(trackedScenes[i].Snapshot);

            return new VFSRuntimeSnapshot(
                isInitialized: Manifest != null,
                backendName: BackendName,
                playMode: PlayMode,
                appVersion: Manifest?.AppVersion ?? VFSPaths.CurrentAppVersion,
                manifestVersion: Manifest?.Version ?? string.Empty,
                isFallbackOffline: false,
                idleUnloadDelaySeconds: 0f,
                isDiagnosticsActive: VFSDiagnosticsTracker.IsActive,
                hasBaseline: VFSDiagnosticsTracker.HasBaseline,
                packages: Array.Empty<VFSPackageSnapshot>(),
                assets: assetList,
                scenes: sceneSnapshots,
                handles: VFSDiagnosticsTracker.CaptureHandleSnapshots(Time.realtimeSinceStartup),
                downloads: VFSDownloadStateSnapshot.Empty,
                diskCoverage: CreateEditorDiskCoverage(),
                recentEvents: VFSDiagnosticsTracker.CaptureRecentEvents());
        }

        private static VFSDiskCoverageSnapshot CreateEditorDiskCoverage()
        {
            return new VFSDiskCoverageSnapshot(
                isComputed: true,
                totalManifestPackages: 0,
                totalManifestBytes: 0UL,
                buildInPackages: 0,
                buildInBytes: 0UL,
                persistentActivePackages: 0,
                persistentActiveBytes: 0UL,
                missingPackages: 0,
                missingBytes: 0UL,
                persistentTotalBytes: 0UL,
                persistentReclaimableBytes: 0UL,
                persistentDownloadTempBytes: 0UL,
                persistentReclaimableFileCount: 0,
                packages: Array.Empty<VFSDiskPackageItem>());
        }

        public void Shutdown()
        {
            if (isShutdown)
                return;

            isShutdown = true;
            SceneManager.sceneUnloaded -= OnUnitySceneUnloaded;

            for (int i = pendingScenes.Count - 1; i >= 0; i--)
            {
                PendingEditorScene pending = pendingScenes[i];
                if (pending.Op != null && !pending.Op.allowSceneActivation)
                    pending.Op.allowSceneActivation = true;
                if (pending.State != null && pending.State.IsValid(pending.Generation) && !pending.State.IsDone)
                    pending.State.MarkCanceled("VFS 已关闭。");
            }
            pendingScenes.Clear();

            trackedAssets.Clear();
            trackedScenes.Clear();
            Manifest = null;
        }

        private void OnUnitySceneUnloaded(Scene unloadedScene)
        {
            for (int i = trackedScenes.Count - 1; i >= 0; i--)
            {
                if (trackedScenes[i].Scene == unloadedScene)
                    trackedScenes.RemoveAt(i);
            }
        }

        private HandleState LoadAssetInternal(VFSAssetInfo info, Type assetType, string subAssetName, bool isAsync)
        {
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            UnityEngine.Object obj;
            if (string.IsNullOrEmpty(subAssetName))
            {
                obj = AssetDatabase.LoadAssetAtPath(info.UnityAssetPath, assetType);
            }
            else
            {
                obj = null;
                UnityEngine.Object[] all = AssetDatabase.LoadAllAssetsAtPath(info.UnityAssetPath);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null &&
                            assetType.IsInstanceOfType(all[i]) &&
                            string.Equals(all[i].name, subAssetName, StringComparison.Ordinal))
                        {
                            obj = all[i];
                            break;
                        }
                    }
                }
            }

            if (obj == null)
            {
                string targetDesc = string.IsNullOrEmpty(subAssetName)
                    ? info.UnityAssetPath
                    : $"{info.UnityAssetPath}[{subAssetName}]";
                return HandleState.CreateImmediateFailure($"AssetDatabase 未找到资产: {targetDesc}");
            }

            TrackedAsset tracked = Track(info);
            HandleState state = HandleState.CreateImmediateAssetSuccess(obj, () => ReleaseTracked(tracked));
            VFSHandleOperationKind opKind = string.IsNullOrEmpty(subAssetName)
                ? VFSHandleOperationKind.LoadAsset
                : VFSHandleOperationKind.LoadSubAsset;
            VFSDiagnosticsTracker.TrackHandle(state, state.Generation, opKind, isAsync, info.VfsPath, info.PackageName, assetType?.Name);
            return state;
        }

        private HandleState LoadAllSubAssetsInternal(VFSAssetInfo info, Type assetType, bool isAsync)
        {
            if (info.Kind != VFSAssetKind.Asset)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是普通资产（实际为 {info.Kind}）。");

            Type elementType = assetType != null && typeof(UnityEngine.Object).IsAssignableFrom(assetType)
                ? assetType
                : typeof(UnityEngine.Object);

            UnityEngine.Object[] all = AssetDatabase.LoadAllAssetsAtPath(info.UnityAssetPath);
            var matched = new List<UnityEngine.Object>();
            if (all != null)
            {
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && elementType.IsInstanceOfType(all[i]))
                        matched.Add(all[i]);
                }
            }

            if (matched.Count == 0)
                return HandleState.CreateImmediateFailure($"AssetDatabase 未找到类型为 {elementType.Name} 的子资产: {info.UnityAssetPath}");

            var typed = (UnityEngine.Object[])Array.CreateInstance(elementType, matched.Count);
            for (int i = 0; i < matched.Count; i++)
                typed[i] = matched[i];

            TrackedAsset tracked = Track(info);
            HandleState state = HandleState.CreateImmediateSubAssetsSuccess(typed, () => ReleaseTracked(tracked));
            VFSDiagnosticsTracker.TrackHandle(state, state.Generation, VFSHandleOperationKind.LoadAllSubAssets, isAsync, info.VfsPath, info.PackageName, elementType.Name);
            return state;
        }

        private HandleState LoadRawInternal(VFSAssetInfo info, bool isAsync)
        {
            if (info.Kind != VFSAssetKind.RawFile)
                return HandleState.CreateImmediateFailure($"资源 '{info.VfsPath}' 不是 RawFile（实际为 {info.Kind}）。");

            string fullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, info.UnityAssetPath);
            if (!File.Exists(fullPath))
                return HandleState.CreateImmediateFailure($"RawFile 不存在: {fullPath}");

            TrackedAsset tracked = Track(info);
            byte[] ReadBytes(bool cache)
            {
                if (tracked.CachedRawBytes != null)
                    return tracked.CachedRawBytes;
                byte[] data = File.ReadAllBytes(fullPath);
                if (cache)
                    tracked.CachedRawBytes = data;
                return data;
            }

            HandleState state = HandleState.CreateImmediateRawSuccess(
                fullPath,
                ReadBytes,
                () => ReadBytes(cache: true),
                () => ReleaseTracked(tracked));
            VFSDiagnosticsTracker.TrackHandle(state, state.Generation, VFSHandleOperationKind.LoadRawFile, isAsync, info.VfsPath, info.PackageName, "RawFile");
            return state;
        }

        private async UniTaskVoid LoadEditorSceneAsync(
            VFSAssetInfo info,
            LoadSceneParameters parameters,
            HandleState state,
            int gen,
            Func<bool> getAllowActivation,
            Func<bool> isCancelRequested,
            Action<AsyncOperation> setOp,
            Action<float> setProgress)
        {
            var pending = new PendingEditorScene
            {
                State = state,
                Generation = gen
            };
            pendingScenes.Add(pending);

            try
            {
                if (isShutdown)
                {
                    if (state.IsValid(gen) && !state.IsDone)
                        state.MarkCanceled("VFS 已关闭。");
                    return;
                }

                AsyncOperation op = EditorSceneManager.LoadSceneAsyncInPlayMode(info.UnityAssetPath, parameters);
                if (op == null)
                {
                    state.MarkFailed($"Editor 无法异步加载场景: {info.UnityAssetPath}");
                    return;
                }

                pending.Op = op;
                setOp(op);
                op.allowSceneActivation = getAllowActivation();
                while (!op.isDone)
                {
                    if ((isCancelRequested() || isShutdown) && !op.allowSceneActivation)
                        op.allowSceneActivation = true;
                    else if (!isCancelRequested() && !isShutdown && op.allowSceneActivation != getAllowActivation())
                        op.allowSceneActivation = getAllowActivation();

                    setProgress(op.progress);
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                if (isShutdown)
                {
                    if (state.IsValid(gen) && !state.IsDone)
                        state.MarkCanceled("VFS 已关闭。");
                    return;
                }

                Scene scene = FindNewlyLoadedEditorScene(info.UnityAssetPath);
                if (isCancelRequested())
                {
                    if (parameters.loadSceneMode == LoadSceneMode.Additive && scene.IsValid() && scene.isLoaded)
                        SceneManager.UnloadSceneAsync(scene);
                    return;
                }

                trackedScenes.Add(new TrackedScene
                {
                    Scene = scene,
                    Snapshot = new VFSSceneSnapshot(info.VfsPath, scene.name, "editor_assetdatabase", VFSStatus.Succeed)
                });
                setProgress(1f);

                if (state.IsValid(gen))
                    state.MarkSceneSucceeded(scene);
            }
            catch (Exception ex)
            {
                if (state.IsValid(gen))
                    state.MarkFailed(ex.Message);
            }
            finally
            {
                pendingScenes.Remove(pending);
            }
        }

        private Scene FindNewlyLoadedEditorScene(string scenePath)
        {
            var trackedHandles = new HashSet<int>();
            for (int i = 0; i < trackedScenes.Count; i++)
            {
                if (trackedScenes[i].Scene.IsValid())
                    trackedHandles.Add(trackedScenes[i].Scene.handle);
            }

            for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                Scene candidate = SceneManager.GetSceneAt(i);
                if (candidate.IsValid() &&
                    string.Equals(VFSUtility.NormalizeUnityPath(candidate.path), scenePath, StringComparison.OrdinalIgnoreCase) &&
                    !trackedHandles.Contains(candidate.handle))
                {
                    return candidate;
                }
            }

            return SceneManager.GetSceneByPath(scenePath);
        }

        private TrackedAsset Track(VFSAssetInfo info)
        {
            string key = info.Kind == VFSAssetKind.RawFile ? $"raw|{info.Guid}" : info.Guid;
            if (!trackedAssets.TryGetValue(key, out TrackedAsset tracked))
            {
                tracked = new TrackedAsset(info);
                trackedAssets.Add(key, tracked);
            }
            tracked.RefCount++;
            return tracked;
        }

        private static void ReleaseTracked(TrackedAsset tracked)
        {
            if (tracked.RefCount > 0)
                tracked.RefCount--;
        }
    }
}
