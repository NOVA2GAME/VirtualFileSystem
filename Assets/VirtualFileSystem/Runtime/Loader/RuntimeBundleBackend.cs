using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// 真实 AssetBundle / RawFile 运行后端（Player 与 Editor 真实 AB 模式共用）。
    /// </summary>
    internal sealed class RuntimeBundleBackend : IVFSBackend
    {
        private readonly IFileStorage storage;
        private VFSDownloadManager downloadManager;
        private VFSDownloadManager activeInitDownloadManager;
        private VFSResourceManager resourceManager;
        private CancellationTokenSource idleUnloadLoopCts;
        private VFSDiskCoverageSnapshot cachedDiskCoverage = VFSDiskCoverageSnapshot.Empty;
        private VFSSharedAsyncGate<VFSDiskCoverageSnapshot> activeDiskRefreshGate;
        private bool isShutdown;

        public string BackendName => "RuntimeBundle";
        public VFSManifest Manifest { get; private set; }
        public VFSPlayMode PlayMode { get; private set; }
        public bool IsFallbackOffline { get; private set; }

        public float IdleUnloadDelaySeconds
        {
            get => resourceManager != null ? resourceManager.IdleUnloadDelaySeconds : 0f;
            set
            {
                float prev = resourceManager != null ? resourceManager.IdleUnloadDelaySeconds : 0f;
                float clamped = Math.Max(0f, value);
                if (resourceManager != null)
                    resourceManager.IdleUnloadDelaySeconds = clamped;
                SyncIdleUnloadAutoLoop(clamped, restartIfRunning: clamped > 0f && clamped < prev);
            }
        }

        public RuntimeBundleBackend(IFileStorage fileStorage = null)
        {
            storage = fileStorage ?? new WindowsFileStorage();
        }

        public async UniTask InitializeAsync(VFSInitOptions options, CancellationToken ct)
        {
            PlayMode = options.PlayMode;
            var initializer = new VFSInitializer(storage);
            VFSInitResult initResult = await initializer.InitializeAsync(
                options,
                ct,
                onWeakOnlineDownloadManagerChanged: dlMgr => activeInitDownloadManager = dlMgr);
            Manifest = initResult.Manifest;
            IsFallbackOffline = initResult.IsFallbackOffline;

            // 仅 Online 模式允许运行期按需边玩边下；WeakOnline 在启动全量更新/回退结束后运行期等同纯离线态
            VFSPlayMode runtimeDownloadMode = options.PlayMode == VFSPlayMode.Online
                ? VFSPlayMode.Online
                : VFSPlayMode.Standalone;
            IRemoteFileSource runtimeRemote = runtimeDownloadMode == VFSPlayMode.Online ? options.RemoteFileSource : null;

            downloadManager = new VFSDownloadManager(
                storage,
                runtimeRemote,
                runtimeDownloadMode,
                options.MaxConcurrentDownloads,
                onPackageCommitted: OnPackageDownloaded);
            resourceManager = new VFSResourceManager(Manifest, storage, downloadManager);
            IdleUnloadDelaySeconds = options.IdleUnloadDelaySeconds;

            // vfs_monoscripts 体积很小，默认预加载
            await resourceManager.LoadMonoScriptsResidentAsync(ct);

            // 常驻着色器包默认自动加载；高级用法可在 InitOptions 设为 false 后由业务在 Loading 页手动调用 PreloadResidentShadersAsync
            if (options.AutoLoadResidentShaders)
                await resourceManager.LoadResidentShadersAsync(options.WarmUpShaderVariants, ct);

            if (VFSDiagnosticsTracker.IsActive)
                RefreshDiskCoverageInBackground();
        }

        public UniTask PreloadResidentShadersAsync(bool warmUpVariants, CancellationToken ct) =>
            resourceManager.LoadResidentShadersAsync(warmUpVariants, ct);

        public bool TryResolveAssetByPath(string vfsPath, bool rawFile, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByPath(vfsPath, rawFile, out assetInfo);

        public bool TryResolveAllAssetsByPath(string vfsPath, List<VFSAssetInfo> output) =>
            Manifest.TryGetAllAssetsByPath(vfsPath, output);

        public bool TryResolveAssetByGuid(string guid, bool rawFile, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByGuid(guid, rawFile, out assetInfo);

        public bool TryResolveAnyAssetByGuid(string guid, out VFSAssetInfo assetInfo) =>
            Manifest.TryGetAssetByGuid(guid, out assetInfo);

        public bool IsLocallyReady(VFSAssetInfo assetInfo) =>
            resourceManager.IsLocallyReady(assetInfo);

        public AssetHandle LoadAssetSync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null) =>
            resourceManager.LoadAssetSync(assetInfo, assetType, subAssetName);

        public AssetHandle<T> LoadAssetSync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object =>
            resourceManager.LoadAssetSync<T>(assetInfo, subAssetName);

        public AsyncAssetHandle LoadAssetAsync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null) =>
            resourceManager.LoadAssetAsync(assetInfo, assetType, subAssetName);

        public AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object =>
            resourceManager.LoadAssetAsync<T>(assetInfo, subAssetName);

        public SubAssetsHandle<T> LoadAllSubAssetsSync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object =>
            resourceManager.LoadAllSubAssetsSync<T>(assetInfo);

        public AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object =>
            resourceManager.LoadAllSubAssetsAsync<T>(assetInfo);

        public RawAssetHandle LoadRawFileSync(VFSAssetInfo assetInfo) =>
            resourceManager.LoadRawFileSync(assetInfo);

        public AsyncRawAssetHandle LoadRawFileAsync(VFSAssetInfo assetInfo) =>
            resourceManager.LoadRawFileAsync(assetInfo);

        public SceneHandle LoadSceneSync(VFSAssetInfo assetInfo, LoadSceneParameters parameters) =>
            resourceManager.LoadSceneSync(assetInfo, parameters);

        public AsyncSceneHandle LoadSceneAsync(VFSAssetInfo assetInfo, LoadSceneParameters parameters, bool allowSceneActivation) =>
            resourceManager.LoadSceneAsync(assetInfo, parameters, allowSceneActivation);

        public bool TryAcquireCloneLease(string guid, out HandleState state, out int generation) =>
            resourceManager.TryAcquireCloneLease(guid, out state, out generation);

        public VFSDownloadHandle CreateDownload(IEnumerable<VFSAssetInfo> assets)
        {
            var packages = new List<VFSPackageInfo>();
            if (assets != null)
            {
                foreach (VFSAssetInfo asset in assets)
                {
                    if (asset == null)
                        continue;
                    List<VFSPackageInfo> deps = Manifest.GetAllDependencies(asset.PackageName, includeSelf: true);
                    packages.AddRange(deps);
                }
            }
            return downloadManager.CreateBatchDownload(packages);
        }

        public VFSDownloadHandle CreateDownloadAll()
        {
            return downloadManager.CreateBatchDownload(new List<VFSPackageInfo>(Manifest.Packages));
        }

        public UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets) =>
            resourceManager.UnloadUnusedAsync(unloadUnityUnusedAssets);

        public void TickIdleUnload(float currentTimeSeconds) =>
            resourceManager?.TickIdleUnload(currentTimeSeconds);

        public ulong GetPersistentCacheSizeBytes() =>
            storage.GetPersistentCacheSizeBytes();

        public UniTask<VFSDiskCoverageSnapshot> RefreshDiskCoverageAsync(CancellationToken ct = default)
        {
            if (isShutdown || Manifest == null)
                return UniTask.FromResult(VFSDiskCoverageSnapshot.Empty);

            VFSSharedAsyncGate<VFSDiskCoverageSnapshot> gate = activeDiskRefreshGate;
            if (gate == null)
            {
                gate = new VFSSharedAsyncGate<VFSDiskCoverageSnapshot>();
                activeDiskRefreshGate = gate;
                RunDiskCoverageRefreshSingleFlightAsync(gate).Forget();
            }

            return gate.WaitAsync(ct);
        }

        private async UniTaskVoid RunDiskCoverageRefreshSingleFlightAsync(VFSSharedAsyncGate<VFSDiskCoverageSnapshot> gate)
        {
            VFSDiskCoverageSnapshot result = VFSDiskCoverageSnapshot.Empty;
            Exception failure = null;
            try
            {
                VFSManifest targetManifest = Manifest;
                if (!isShutdown && targetManifest != null)
                {
                    List<string> loadedNames = resourceManager != null ? resourceManager.CollectLoadedPackageNames() : null;
                    result = await storage.ComputeDiskCoverageAsync(targetManifest, loadedNames, CancellationToken.None);
                    if (!isShutdown && ReferenceEquals(Manifest, targetManifest))
                        cachedDiskCoverage = result;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (ReferenceEquals(activeDiskRefreshGate, gate))
                    activeDiskRefreshGate = null;
            }

            if (failure != null && !isShutdown)
                gate.Fail(failure);
            else
                gate.Complete(result);
        }

        public async UniTask ClearUnusedCacheAsync()
        {
            HashSet<string> protectedFiles = resourceManager.GetProtectedPackageFileNames();
            downloadManager?.CollectInFlightPackageFileNames(protectedFiles);
            VFSManifest activeManifest = Manifest;
            await UniTask.RunOnThreadPool(() => storage.CleanUnusedPersistentFiles(activeManifest, protectedFiles));
            VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Info, "Cache", "已执行 ClearUnusedCacheAsync 清理过期持久化缓存");
            if (VFSDiagnosticsTracker.IsActive)
                RefreshDiskCoverageInBackground();
        }

        public async UniTask ClearAllCacheAsync()
        {
            await resourceManager.UnloadUnusedAsync(unloadUnityUnusedAssets: false);
            HashSet<string> protectedFiles = resourceManager.GetProtectedPackageFileNames();
            downloadManager?.CollectInFlightPackageFileNames(protectedFiles);
            downloadManager?.BeginCacheClearBarrier();
            try
            {
                await UniTask.RunOnThreadPool(() => storage.ClearAllPersistentCache(protectedFiles));
                VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Info, "Cache", "已执行 ClearAllCacheAsync 清空未锁定持久化缓存");
            }
            finally
            {
                downloadManager?.EndCacheClearBarrier();
            }

            if (VFSDiagnosticsTracker.IsActive)
                RefreshDiskCoverageInBackground();
        }

        public VFSRuntimeSnapshot CaptureSnapshot()
        {
            VFSDownloadStateSnapshot dlSnapshot = downloadManager != null
                ? downloadManager.CaptureSnapshot()
                : activeInitDownloadManager != null
                    ? activeInitDownloadManager.CaptureSnapshot()
                    : VFSDownloadStateSnapshot.Empty;

            if (resourceManager == null)
            {
                return new VFSRuntimeSnapshot(
                    isInitialized: false,
                    backendName: BackendName,
                    playMode: PlayMode,
                    appVersion: VFSPaths.CurrentAppVersion,
                    manifestVersion: Manifest?.Version ?? string.Empty,
                    isFallbackOffline: IsFallbackOffline,
                    idleUnloadDelaySeconds: 0f,
                    isDiagnosticsActive: VFSDiagnosticsTracker.IsActive,
                    hasBaseline: VFSDiagnosticsTracker.HasBaseline,
                    packages: Array.Empty<VFSPackageSnapshot>(),
                    assets: Array.Empty<VFSAssetSnapshot>(),
                    scenes: Array.Empty<VFSSceneSnapshot>(),
                    handles: VFSDiagnosticsTracker.CaptureHandleSnapshots(Time.realtimeSinceStartup),
                    downloads: dlSnapshot,
                    diskCoverage: cachedDiskCoverage,
                    recentEvents: VFSDiagnosticsTracker.CaptureRecentEvents());
            }

            return resourceManager.CaptureSnapshot(
                BackendName,
                PlayMode,
                IsFallbackOffline,
                dlSnapshot,
                cachedDiskCoverage);
        }

        public void Shutdown()
        {
            isShutdown = true;
            StopIdleUnloadAutoLoop();
            activeInitDownloadManager = null;
            downloadManager?.Shutdown();
            resourceManager?.Shutdown();
            storage?.FlushVerifiedCache();
            downloadManager = null;
            resourceManager = null;
            Manifest = null;
            VFSSharedAsyncGate<VFSDiskCoverageSnapshot> pendingDiskGate = activeDiskRefreshGate;
            activeDiskRefreshGate = null;
            pendingDiskGate?.Complete(VFSDiskCoverageSnapshot.Empty);
            cachedDiskCoverage = VFSDiskCoverageSnapshot.Empty;
        }

        private void OnPackageDownloaded()
        {
            if (VFSDiagnosticsTracker.IsActive)
                RefreshDiskCoverageInBackground();
        }

        private void RefreshDiskCoverageInBackground()
        {
            if (activeDiskRefreshGate != null || isShutdown || Manifest == null)
                return;

            RefreshDiskCoverageAsync().Forget();
        }

        private void SyncIdleUnloadAutoLoop(float delaySeconds, bool restartIfRunning = false)
        {
            if (isShutdown || resourceManager == null || delaySeconds <= 0f)
            {
                StopIdleUnloadAutoLoop();
                return;
            }

            if (idleUnloadLoopCts != null)
            {
                if (!restartIfRunning)
                    return;
                StopIdleUnloadAutoLoop();
            }

            idleUnloadLoopCts = new CancellationTokenSource();
            RunIdleUnloadAutoLoopAsync(idleUnloadLoopCts.Token).Forget();
        }

        private void StopIdleUnloadAutoLoop()
        {
            CancellationTokenSource cts = idleUnloadLoopCts;
            idleUnloadLoopCts = null;
            if (cts == null)
                return;

            try
            {
                if (!cts.IsCancellationRequested)
                    cts.Cancel();
            }
            catch
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        private async UniTaskVoid RunIdleUnloadAutoLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && !isShutdown && resourceManager != null)
                {
                    float delay = resourceManager.IdleUnloadDelaySeconds;
                    if (delay <= 0f)
                        return;

                    // 自适应轮询间隔（下限 0.1s、上限 5.0s）：小延迟及时回收，常规延迟低频巡检
                    float intervalSeconds = Math.Min(5.0f, Math.Max(0.1f, delay * 0.25f));
                    await UniTask.Delay(TimeSpan.FromSeconds(intervalSeconds), ignoreTimeScale: true, cancellationToken: ct);

                    if (ct.IsCancellationRequested || isShutdown || resourceManager == null)
                        return;

                    resourceManager.TickIdleUnload(Time.realtimeSinceStartup);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
