using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// VFSAssetReference / VFSSceneReference / VFSRawReference 便捷扩展方法：
    /// 全部薄委托至 VirtualFileSystem 静态入口，使各引用类型在 IDE 中仅暴露合法的加载与实例化操作；
    /// 扩展方法天然兼容 null 引用（不会抛 NullReferenceException，按 VFS 契约返回 false / null / Failed 句柄）。
    /// </summary>
    public static class VFSAssetReferenceExtensions
    {
        // =====================================================================
        // 通用存在性、本地就绪与预下载
        // =====================================================================

        public static bool Contains(this VFSAssetReference reference) =>
            VirtualFileSystem.Contains(reference);

        public static bool Contains<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.Contains(reference);

        public static bool IsLocallyReady(this VFSAssetReference reference) =>
            VirtualFileSystem.IsLocallyReady(reference);

        public static bool IsLocallyReady<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.IsLocallyReady(reference);

        public static VFSDownloadHandle CreateDownload(this VFSAssetReference reference) =>
            VirtualFileSystem.CreateDownload(reference);

        // =====================================================================
        // 强类型普通资产与子资产（VFSAssetReference<T>）
        // =====================================================================

        public static AssetHandle<T> LoadAsset<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.LoadAsset(reference);

        public static AsyncAssetHandle<T> LoadAssetAsync<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.LoadAssetAsync(reference);

        public static SubAssetsHandle<T> LoadAllSubAssets<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.LoadAllSubAssets<T>(reference);

        public static AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(this VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            VirtualFileSystem.LoadAllSubAssetsAsync<T>(reference);

        // =====================================================================
        // 预制体托管实例化（GameObject 与强类型 Component）
        // =====================================================================

        public static GameObject Instantiate(
            this VFSAssetReference<GameObject> reference,
            Transform parent = null,
            bool worldPositionStays = false) =>
            VirtualFileSystem.Instantiate(reference, parent, worldPositionStays);

        public static GameObject Instantiate(
            this VFSAssetReference<GameObject> reference,
            Vector3 position,
            Quaternion rotation,
            Transform parent = null) =>
            VirtualFileSystem.Instantiate(reference, position, rotation, parent);

        public static AsyncInstantiateHandle InstantiateAsync(
            this VFSAssetReference<GameObject> reference,
            Transform parent = null,
            bool worldPositionStays = false) =>
            VirtualFileSystem.InstantiateAsync(reference, parent, worldPositionStays);

        public static AsyncInstantiateHandle InstantiateAsync(
            this VFSAssetReference<GameObject> reference,
            Vector3 position,
            Quaternion rotation,
            Transform parent = null) =>
            VirtualFileSystem.InstantiateAsync(reference, position, rotation, parent);

        public static T Instantiate<T>(
            this VFSAssetReference<T> reference,
            Transform parent = null,
            bool worldPositionStays = false) where T : Component =>
            VirtualFileSystem.Instantiate(reference, parent, worldPositionStays);

        public static T Instantiate<T>(
            this VFSAssetReference<T> reference,
            Vector3 position,
            Quaternion rotation,
            Transform parent = null) where T : Component =>
            VirtualFileSystem.Instantiate(reference, position, rotation, parent);

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(
            this VFSAssetReference<T> reference,
            Transform parent = null,
            bool worldPositionStays = false) where T : Component =>
            VirtualFileSystem.InstantiateAsync(reference, parent, worldPositionStays);

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(
            this VFSAssetReference<T> reference,
            Vector3 position,
            Quaternion rotation,
            Transform parent = null) where T : Component =>
            VirtualFileSystem.InstantiateAsync(reference, position, rotation, parent);

        // =====================================================================
        // 场景专用弱引用（VFSSceneReference）
        // =====================================================================

        public static SceneHandle LoadScene(
            this VFSSceneReference reference,
            LoadSceneMode mode = LoadSceneMode.Single) =>
            VirtualFileSystem.LoadScene(reference, mode);

        public static SceneHandle LoadScene(
            this VFSSceneReference reference,
            LoadSceneParameters parameters) =>
            VirtualFileSystem.LoadScene(reference, parameters);

        public static AsyncSceneHandle LoadSceneAsync(
            this VFSSceneReference reference,
            LoadSceneMode mode = LoadSceneMode.Single,
            bool allowSceneActivation = true,
            LocalPhysicsMode physicsMode = LocalPhysicsMode.None) =>
            VirtualFileSystem.LoadSceneAsync(reference, mode, allowSceneActivation, physicsMode);

        // =====================================================================
        // Raw 原始文件专用弱引用（VFSRawReference）
        // =====================================================================

        public static RawAssetHandle LoadRawFile(this VFSRawReference reference) =>
            VirtualFileSystem.LoadRawFile(reference);

        public static AsyncRawAssetHandle LoadRawFileAsync(this VFSRawReference reference) =>
            VirtualFileSystem.LoadRawFileAsync(reference);
    }
}
