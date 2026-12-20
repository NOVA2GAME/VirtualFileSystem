using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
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
        private VFSResourceManager resourceManager;

        public string BackendName => "RuntimeBundle";
        public VFSManifest Manifest { get; private set; }
        public VFSPlayMode PlayMode { get; private set; }
        public bool IsFallbackOffline { get; private set; }

        public float IdleUnloadDelaySeconds
        {
            get => resourceManager != null ? resourceManager.IdleUnloadDelaySeconds : 0f;
            set
            {
                if (resourceManager != null)
                    resourceManager.IdleUnloadDelaySeconds = value;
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
            VFSInitResult initResult = await initializer.InitializeAsync(options, ct);
            Manifest = initResult.Manifest;
            IsFallbackOffline = initResult.IsFallbackOffline;

            // 仅 Online 模式允许运行期按需边玩边下；WeakOnline 在启动全量更新/回退结束后运行期等同纯离线态
            VFSPlayMode runtimeDownloadMode = options.PlayMode == VFSPlayMode.Online
                ? VFSPlayMode.Online
                : VFSPlayMode.Standalone;
            IRemoteFileSource runtimeRemote = runtimeDownloadMode == VFSPlayMode.Online ? options.RemoteFileSource : null;

            downloadManager = new VFSDownloadManager(storage, runtimeRemote, runtimeDownloadMode, options.MaxConcurrentDownloads);
            resourceManager = new VFSResourceManager(Manifest, storage, downloadManager)
            {
                IdleUnloadDelaySeconds = Math.Max(0f, options.IdleUnloadDelaySeconds)
            };

            // vfs_monoscripts 体积很小，默认预加载
            await resourceManager.LoadMonoScriptsResidentAsync(ct);

            // 常驻着色器包默认自动加载；高级用法可在 InitOptions 设为 false 后由业务在 Loading 页手动调用 PreloadResidentShadersAsync
            if (options.AutoLoadResidentShaders)
                await resourceManager.LoadResidentShadersAsync(options.WarmUpShaderVariants, ct);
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

        public async UniTask ClearUnusedCacheAsync()
        {
            HashSet<string> protectedFiles = resourceManager.GetProtectedPackageFileNames();
            VFSManifest activeManifest = Manifest;
            await UniTask.RunOnThreadPool(() => storage.CleanUnusedPersistentFiles(activeManifest, protectedFiles));
        }

        public async UniTask ClearAllCacheAsync()
        {
            await resourceManager.UnloadUnusedAsync(unloadUnityUnusedAssets: false);
            HashSet<string> protectedFiles = resourceManager.GetProtectedPackageFileNames();
            await UniTask.RunOnThreadPool(() => storage.ClearAllPersistentCache(protectedFiles));
        }

        public VFSRuntimeSnapshot CaptureSnapshot() =>
            resourceManager.CaptureSnapshot(BackendName, PlayMode);

        public void Shutdown()
        {
            downloadManager?.Shutdown();
            resourceManager?.Shutdown();
            downloadManager = null;
            resourceManager = null;
            Manifest = null;
        }
    }
}
