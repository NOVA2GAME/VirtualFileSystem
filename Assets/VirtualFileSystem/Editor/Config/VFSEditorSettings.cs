using UnityEditor;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS 编辑器本机偏好设置（全部存于按项目路径隔离的 EditorPrefs，零 SVN 污染）。
    /// </summary>
    public static class VFSEditorSettings
    {
        private static string cachedProjectPrefix;

        private static string ProjectPrefix
        {
            get
            {
                if (string.IsNullOrEmpty(cachedProjectPrefix))
                {
                    string projectHash = VFSUtility
                        .ComputeMd5Hex(VFSUtility.NormalizeUnityPath(VFSEditorPaths.ProjectRootPath).ToLowerInvariant())
                        .Substring(0, 8);
                    cachedProjectPrefix = $"Nova.VFS.{projectHash}.";
                }
                return cachedProjectPrefix;
            }
        }

        /// <summary>
        /// Editor 本地调试后端切换：false = AssetDatabase 快速模拟；true = 真实 RuntimeBundleBackend。
        /// </summary>
        public static bool UseRuntimeBundleInEditor
        {
            get => EditorPrefs.GetBool(ProjectPrefix + "UseRuntimeBundleInEditor", false);
            set => EditorPrefs.SetBool(ProjectPrefix + "UseRuntimeBundleInEditor", value);
        }
    }
}
