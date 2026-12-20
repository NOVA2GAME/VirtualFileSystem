using UnityEditor;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 编辑器启动时自动注册后端切换工厂：
    /// - VFSEditorSettings.UseRuntimeBundleInEditor == false -> EditorAssetDatabaseBackend（快速模拟）
    /// - VFSEditorSettings.UseRuntimeBundleInEditor == true  -> 返回 null，直通真实 RuntimeBundleBackend（测真实 AB + 离线覆盖 + 远端热更）
    /// </summary>
    [InitializeOnLoad]
    internal static class VFSEditorBootstrap
    {
        static VFSEditorBootstrap()
        {
            VirtualFileSystem.EditorBackendFactory = CreateEditorBackendOrNull;
            VirtualFileSystem.EditorSimulationBackendFactory = () => new EditorAssetDatabaseBackend();
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static IVFSBackend CreateEditorBackendOrNull()
        {
            if (VFSEditorSettings.UseRuntimeBundleInEditor)
                return null;

            return new EditorAssetDatabaseBackend();
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode)
                VirtualFileSystem.Shutdown();
        }
    }
}
