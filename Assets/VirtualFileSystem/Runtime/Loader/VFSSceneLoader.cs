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
    /// VFS 场景加载与生命周期追踪器（internal）：
    /// 负责同步/异步场景加载、AllowSceneActivation 挂起与取消防卡死、依赖包临时钉住及 sceneUnloaded 自动回收。
    /// </summary>
    internal sealed class VFSSceneLoader
    {
        private sealed class SceneEntry
        {
            public readonly VFSAssetInfo Info;
            public readonly List<VFSPackageEntry> HeldPackages = new List<VFSPackageEntry>();
            public HandleState HandleState;
            public int HandleGeneration;
            public Scene LoadedScene;
            public string SceneName;
            public string ScenePath;
            public VFSStatus Status = VFSStatus.Loading;
            public bool IsReleased;
            public CancellationTokenSource LoadCts;
            public AsyncOperation UnitySceneOp;

            public SceneEntry(VFSAssetInfo info)
            {
                Info = info;
                ScenePath = VFSUtility.NormalizeUnityPath(info.UnityAssetPath);
                SceneName = Path.GetFileNameWithoutExtension(ScenePath);
            }
        }

        private readonly VFSManifest manifest;
        private readonly VFSPackageStore packageStore;
        private readonly List<SceneEntry> scenes = new List<SceneEntry>();
        private bool isShutdown;

        public VFSSceneLoader(VFSManifest manifest, VFSPackageStore packageStore)
        {
            this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            this.packageStore = packageStore ?? throw new ArgumentNullException(nameof(packageStore));
            SceneManager.sceneUnloaded += OnUnitySceneUnloaded;
        }

        public SceneHandle LoadSceneSync(VFSAssetInfo info, LoadSceneParameters parameters)
        {
            if (isShutdown)
                return FailedSceneSync("VFS 已关闭。");
            if (info == null)
                return FailedSceneSync("场景元数据为空。");
            if (info.Kind != VFSAssetKind.Scene)
                return FailedSceneSync($"资源 '{info.VfsPath}' 不是场景（实际为 {info.Kind}）。");

            if (!packageStore.TryLoadPackageChainSync(info.PackageName, out List<VFSPackageEntry> chain, out string error))
                return FailedSceneSync(error);

            var sceneEntry = new SceneEntry(info);
            for (int i = 0; i < chain.Count; i++)
            {
                packageStore.AddPackageRef(chain[i]);
                sceneEntry.HeldPackages.Add(chain[i]);
            }

            try
            {
                Scene loadedScene = SceneManager.LoadScene(sceneEntry.ScenePath, parameters);
                if (!loadedScene.IsValid())
                {
                    ReleaseSceneEntry(sceneEntry);
                    return FailedSceneSync($"场景同步加载失败: {sceneEntry.ScenePath}");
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
            sceneEntry.LoadCts = cts;
            float progress = 0f;
            AsyncOperation unitySceneOp = null;
            bool allowActivation = allowSceneActivation;
            bool cancelRequested = false;

            HandleState state = HandleState.Rent(
                releaseCallback: null,
                cancelCallback: () =>
                {
                    cancelRequested = true;
                    CancellationTokenSource activeCts = sceneEntry.LoadCts;
                    if (activeCts != null && !activeCts.IsCancellationRequested)
                        activeCts.Cancel();

                    // 若已进入原生 SceneManager.LoadSceneAsync 且处于挂起态（allowSceneActivation=false），
                    // 无论 Additive 还是 Single 都必须放行激活以防卡死 Unity 异步场景队列：
                    // - Additive 会在激活完成后立即卸载并自动回收包计数；
                    // - Single 在 Unity 引擎层面不可中止，放行激活可避免队列永久停滞并确保后续切场景正常回收包计数。
                    if (unitySceneOp != null && !unitySceneOp.allowSceneActivation)
                    {
                        if (parameters.loadSceneMode == LoadSceneMode.Single)
                        {
                            Debug.LogWarning(
                                $"[VFS] 场景 '{sceneEntry.SceneName}' 已进入 Unity Single 异步加载阶段（不可中止），" +
                                "为避免卡死 Unity 异步场景队列已放行场景激活并保留生命周期追踪。");
                        }
                        unitySceneOp.allowSceneActivation = true;
                    }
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
                op =>
                {
                    unitySceneOp = op;
                    sceneEntry.UnitySceneOp = op;
                },
                p => progress = p,
                cts).Forget();

            return new AsyncSceneHandle(state, gen);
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
            var pinnedEntries = new List<VFSPackageEntry>();
            bool ownershipTransferred = false;
            try
            {
                List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(sceneEntry.Info.PackageName, includeSelf: true);
                if (depInfos.Count == 0)
                    throw new KeyNotFoundException($"清单中未找到场景包: {sceneEntry.Info.PackageName}");

                pinnedEntries.Capacity = depInfos.Count;
                for (int i = 0; i < depInfos.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");

                    VFSPackageEntry pkg = packageStore.GetOrCreatePackageEntry(depInfos[i]);
                    await packageStore.EnsurePackageLoadedAsync(pkg, ct);
                    if (isShutdown)
                        throw new OperationCanceledException("VFS 已关闭。");

                    packageStore.AddPackageRef(pkg);
                    pinnedEntries.Add(pkg);
                    setProgress(0.6f * (i + 1) / depInfos.Count);
                }

                ct.ThrowIfCancellationRequested();
                if (isShutdown || sceneEntry.IsReleased || isCancelRequested())
                {
                    sceneEntry.Status = VFSStatus.Canceled;
                    if (sceneEntry.HandleState != null &&
                        sceneEntry.HandleState.IsValid(sceneEntry.HandleGeneration) &&
                        !sceneEntry.HandleState.IsDone)
                    {
                        sceneEntry.HandleState.MarkCanceled(isShutdown ? "VFS 已关闭。" : null);
                    }
                    ReleaseSceneEntry(sceneEntry);
                    return;
                }

                // 将已钉住的包引用所有权移交 sceneEntry.HeldPackages（不重复加计数）
                for (int i = 0; i < pinnedEntries.Count; i++)
                    sceneEntry.HeldPackages.Add(pinnedEntries[i]);
                ownershipTransferred = true;

                AsyncOperation op = SceneManager.LoadSceneAsync(sceneEntry.ScenePath, parameters);
                if (op == null)
                    throw new InvalidOperationException($"Unity 无法启动场景加载: {sceneEntry.ScenePath}");

                setUnityOp(op);
                op.allowSceneActivation = getAllowActivation();

                while (!op.isDone)
                {
                    if ((isCancelRequested() || isShutdown) && !op.allowSceneActivation)
                        op.allowSceneActivation = true;
                    else if (!isCancelRequested() && !isShutdown && op.allowSceneActivation != getAllowActivation())
                        op.allowSceneActivation = getAllowActivation();

                    setProgress(0.6f + op.progress * 0.4f);
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                sceneEntry.UnitySceneOp = null;
                if (isShutdown)
                {
                    if (sceneEntry.HandleState != null &&
                        sceneEntry.HandleState.IsValid(sceneEntry.HandleGeneration) &&
                        !sceneEntry.HandleState.IsDone)
                    {
                        sceneEntry.HandleState.MarkCanceled("VFS 已关闭。");
                    }
                    ReleaseSceneEntry(sceneEntry);
                    return;
                }

                Scene loaded = FindNewlyLoadedScene(sceneEntry.ScenePath, sceneEntry.SceneName);
                sceneEntry.LoadedScene = loaded;

                if (isCancelRequested())
                {
                    sceneEntry.Status = VFSStatus.Canceled;
                    if (parameters.loadSceneMode == LoadSceneMode.Additive && loaded.IsValid() && loaded.isLoaded)
                    {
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
                if (!ownershipTransferred)
                    packageStore.ReleasePinnedPackages(pinnedEntries);
                sceneEntry.UnitySceneOp = null;
                if (ReferenceEquals(sceneEntry.LoadCts, cts))
                    sceneEntry.LoadCts = null;
                cts.Dispose();
            }
        }

        private Scene FindNewlyLoadedScene(string scenePath, string sceneName)
        {
            var trackedHandles = new HashSet<int>();
            for (int i = 0; i < scenes.Count; i++)
            {
                if (scenes[i].LoadedScene.IsValid())
                    trackedHandles.Add(scenes[i].LoadedScene.handle);
            }

            // 优先按完整 UnityAssetPath 精确匹配，避免跨目录同名场景歧义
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

            Scene byPath = SceneManager.GetSceneByPath(scenePath);
            if (byPath.IsValid())
                return byPath;

            return SceneManager.GetSceneByName(sceneName);
        }

        private void ReleaseSceneEntry(SceneEntry entry)
        {
            if (entry == null || entry.IsReleased)
                return;

            entry.IsReleased = true;
            scenes.Remove(entry);

            for (int i = 0; i < entry.HeldPackages.Count; i++)
                packageStore.ReleasePackageRef(entry.HeldPackages[i]);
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

        public void CollectPackageHolders(Dictionary<string, List<string>> holders)
        {
            if (holders == null)
                return;

            for (int i = 0; i < scenes.Count; i++)
            {
                SceneEntry s = scenes[i];
                if (s.IsReleased || s.HeldPackages.Count == 0)
                    continue;

                string label = $"Scene:{s.Info.VfsPath}";
                for (int p = 0; p < s.HeldPackages.Count; p++)
                {
                    string pkgName = s.HeldPackages[p].Info.PackageName;
                    if (!holders.TryGetValue(pkgName, out List<string> list))
                    {
                        list = new List<string>();
                        holders.Add(pkgName, list);
                    }
                    list.Add(label);
                }
            }
        }

        public List<VFSSceneSnapshot> CaptureSnapshots()
        {
            var sceneSnapshots = new List<VFSSceneSnapshot>(scenes.Count);
            for (int i = 0; i < scenes.Count; i++)
            {
                SceneEntry s = scenes[i];
                sceneSnapshots.Add(new VFSSceneSnapshot(s.Info.VfsPath, s.SceneName, s.Info.PackageName, s.Status));
            }
            return sceneSnapshots;
        }

        public void Shutdown()
        {
            if (isShutdown)
                return;

            isShutdown = true;
            SceneManager.sceneUnloaded -= OnUnitySceneUnloaded;

            for (int i = scenes.Count - 1; i >= 0; i--)
            {
                SceneEntry s = scenes[i];
                CancellationTokenSource activeCts = s.LoadCts;
                if (activeCts != null && !activeCts.IsCancellationRequested)
                {
                    try { activeCts.Cancel(); } catch { }
                }
                if (s.UnitySceneOp != null && !s.UnitySceneOp.allowSceneActivation)
                    s.UnitySceneOp.allowSceneActivation = true;
                if (s.HandleState != null && s.HandleState.IsValid(s.HandleGeneration) && !s.HandleState.IsDone)
                    s.HandleState.MarkCanceled("VFS 已关闭。");
                ReleaseSceneEntry(s);
            }
            scenes.Clear();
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
