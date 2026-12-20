using System;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 监听 Unity 资产导入/删除/移动事件，延迟合并刷新打开中的 VFSBrowser。
    /// </summary>
    internal sealed class VFSAssetSyncPostprocessor : AssetPostprocessor
    {
        private static bool refreshScheduled;
        private static bool reloadConfigFiles;

        private static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            bool hasChanges =
                importedAssets.Length > 0 ||
                deletedAssets.Length > 0 ||
                movedAssets.Length > 0 ||
                movedFromAssetPaths.Length > 0;

            if (!hasChanges)
                return;

            VFSTreeView.InvalidateSubAssetCache(importedAssets, deletedAssets, movedAssets, movedFromAssetPaths);

            if (ContainsVfsConfigPath(importedAssets) ||
                ContainsVfsConfigPath(deletedAssets) ||
                ContainsVfsConfigPath(movedAssets) ||
                ContainsVfsConfigPath(movedFromAssetPaths))
            {
                reloadConfigFiles = true;
            }

            if (refreshScheduled)
                return;

            refreshScheduled = true;
            EditorApplication.delayCall += ExecuteDelayedRefresh;
        }

        private static void ExecuteDelayedRefresh()
        {
            refreshScheduled = false;
            bool shouldReload = reloadConfigFiles;
            reloadConfigFiles = false;

            if (shouldReload)
            {
                if (VFSDiskStore.SuppressNextPostprocessReload)
                {
                    VFSDiskStore.SuppressNextPostprocessReload = false;
                }
                else
                {
                    VFSDiskStore.LoadAll();
                }
            }
            else
            {
                VFSDiskStore.SyncWithAssetDatabase();
            }

            VFSBrowser[] browsers = Resources.FindObjectsOfTypeAll<VFSBrowser>();
            for (int i = 0; i < browsers.Length; i++)
                browsers[i].NotifyExternalTreeChanged();
        }

        private static bool ContainsVfsConfigPath(string[] paths)
        {
            string prefix = VFSEditorPaths.ConfigDirectoryAssetPath + "/";
            for (int i = 0; i < paths.Length; i++)
            {
                string normalized = VFSUtility.NormalizeUnityPath(paths[i]);
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
