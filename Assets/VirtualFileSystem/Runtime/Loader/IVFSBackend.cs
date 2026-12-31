using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 运行后端抽象（支持 RuntimeBundleBackend 与 EditorAssetDatabaseBackend 一键切换）。
    /// </summary>
    internal interface IVFSBackend
    {
        string BackendName { get; }
        VFSManifest Manifest { get; }
        VFSPlayMode PlayMode { get; }
        bool IsFallbackOffline { get; }

        UniTask InitializeAsync(VFSInitOptions options, CancellationToken ct);
        UniTask PreloadResidentShadersAsync(bool warmUpVariants, CancellationToken ct);

        bool TryResolveAssetByPath(string vfsPath, bool rawFile, out VFSAssetInfo assetInfo);
        bool TryResolveAllAssetsByPath(string vfsPath, List<VFSAssetInfo> output);
        bool TryResolveAssetByGuid(string guid, bool rawFile, out VFSAssetInfo assetInfo);
        bool TryResolveAnyAssetByGuid(string guid, out VFSAssetInfo assetInfo);
        bool IsLocallyReady(VFSAssetInfo assetInfo);

        AssetHandle LoadAssetSync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null);
        AssetHandle<T> LoadAssetSync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object;
        AsyncAssetHandle LoadAssetAsync(VFSAssetInfo assetInfo, Type assetType, string subAssetName = null);
        AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetInfo assetInfo, string subAssetName = null) where T : UnityEngine.Object;

        SubAssetsHandle<T> LoadAllSubAssetsSync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object;
        AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetInfo assetInfo) where T : UnityEngine.Object;

        RawAssetHandle LoadRawFileSync(VFSAssetInfo assetInfo);
        AsyncRawAssetHandle LoadRawFileAsync(VFSAssetInfo assetInfo);

        SceneHandle LoadSceneSync(VFSAssetInfo assetInfo, LoadSceneParameters parameters);
        AsyncSceneHandle LoadSceneAsync(VFSAssetInfo assetInfo, LoadSceneParameters parameters, bool allowSceneActivation);

        bool TryAcquireCloneLease(string guid, out HandleState state, out int generation);

        VFSDownloadHandle CreateDownload(IEnumerable<VFSAssetInfo> assets);
        VFSDownloadHandle CreateDownloadAll();

        UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets);
        void TickIdleUnload(float currentTimeSeconds);
        ulong GetPersistentCacheSizeBytes();
        UniTask<VFSDiskCoverageSnapshot> RefreshDiskCoverageAsync(CancellationToken ct = default);
        UniTask ClearUnusedCacheAsync();
        UniTask ClearAllCacheAsync();
        VFSRuntimeSnapshot CaptureSnapshot();
        void Shutdown();
    }
}
