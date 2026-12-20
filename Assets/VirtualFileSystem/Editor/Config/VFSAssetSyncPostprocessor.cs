using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 监听 Unity 资产导入/删除/移动事件，按路径相关性过滤后延迟合并刷新打开中的 VFSBrowser。
    /// </summary>
    internal sealed class VFSAssetSyncPostprocessor : AssetPostprocessor
    {
        private static bool refreshScheduled;
        private static bool reloadConfigFiles;
        private static readonly HashSet<string> PendingChangedPaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

            CollectPaths(importedAssets);
            CollectPaths(deletedAssets);
            CollectPaths(movedAssets);
            CollectPaths(movedFromAssetPaths);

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

        private static void CollectPaths(string[] paths)
        {
            for (int i = 0; i < paths.Length; i++)
            {
                if (!string.IsNullOrEmpty(paths[i]))
                    PendingChangedPaths.Add(paths[i]);
            }
        }

        private static void ExecuteDelayedRefresh()
        {
            refreshScheduled = false;
            bool shouldReload = reloadConfigFiles;
            reloadConfigFiles = false;

            if (shouldReload)
            {
                PendingChangedPaths.Clear();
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
                bool relevant = VFSDiskStore.IsAnyAssetPathRelevant(PendingChangedPaths);
                PendingChangedPaths.Clear();
                if (!relevant)
                    return;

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
                if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                // 仅监听顶层 Assets/VFS/*.xml 虚拟磁盘配置，忽略 Assets/VFS/Generated/link.xml 等生成物
                string relative = normalized.Substring(prefix.Length);
                if (relative.IndexOf('/') < 0 && relative.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
