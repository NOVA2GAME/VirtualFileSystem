using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 从 VFS 目录树扫描全部显式资源及其完整 Unity 依赖图，构造纯数据节点图供分包策略消费。
    /// </summary>
    public static class DependencyGraphBuilder
    {
        private static readonly HashSet<string> CustomShaderExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".shader",
            ".shadergraph",
            ".shadersubgraph",
            ".compute",
            ".shadervariants"
        };

        // 编译期源码/头文件不进入运行时 AB 分包
        private static readonly HashSet<string> IgnoredCompileOnlyExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cginc",
            ".hlsl",
            ".glslinc",
            ".asmdef",
            ".asmref"
        };

        public static Dictionary<string, VFSBuildAssetNode> BuildGraph(VFSTreeNode root)
        {
            if (root == null)
                throw new ArgumentNullException(nameof(root));

            int conflicts = root.ValidateTreeConflicts();
            if (conflicts > 0)
                throw new InvalidOperationException($"VFS 目录树存在 {conflicts} 处同目录重名冲突，请先在 VFSBrowser 中修复红色警告项。");

            var leafNodes = new List<VFSTreeNode>();
            root.CollectLeafAssets(leafNodes);

            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < leafNodes.Count; i++)
            {
                VFSTreeNode treeNode = leafNodes[i];
                string unityPath = AssetDatabase.GUIDToAssetPath(treeNode.Guid);
                if (string.IsNullOrEmpty(unityPath) || AssetDatabase.IsValidFolder(unityPath))
                    throw new FileNotFoundException($"VFS 节点 '{treeNode.GetVfsPath()}' 指向的资产已丢失 (GUID: {treeNode.Guid})。");

                string vfsPath = treeNode.GetVfsPath();
                if (treeNode.NodeType == VFSNodeType.Scene)
                {
                    VFSBuildAssetNode sceneNode = GetOrScanAsset(treeNode.Guid, unityPath, graph);
                    if (sceneNode != null)
                        sceneNode.AddExplicitPlacement(vfsPath, mergedFolderVfsPath: null);
                    continue;
                }

                if (treeNode.ExportsUnityAsset)
                {
                    VFSBuildAssetNode assetNode = GetOrScanAsset(treeNode.Guid, unityPath, graph);
                    if (assetNode != null)
                        assetNode.AddExplicitPlacement(vfsPath, treeNode.GetMergedFolderVfsPath());
                }

                if (treeNode.ExportsRawFile)
                {
                    VFSBuildAssetNode rawNode = GetOrCreateRawNode(treeNode.Guid, unityPath, graph);
                    rawNode.AddExplicitPlacement(vfsPath, mergedFolderVfsPath: null);
                }
            }

            return graph;
        }

        private static VFSBuildAssetNode GetOrCreateRawNode(
            string guid,
            string unityPath,
            Dictionary<string, VFSBuildAssetNode> graph)
        {
            unityPath = VFSUtility.NormalizeUnityPath(unityPath);
            string key = $"raw:{guid}";
            if (graph.TryGetValue(key, out VFSBuildAssetNode existing))
                return existing;

            ulong fileSize = GetDiskFileSize(unityPath);
            var node = new VFSBuildAssetNode(guid, unityPath, VFSBuildAssetCategory.RawFile, fileSize);
            graph.Add(key, node);
            return node;
        }

        private static VFSBuildAssetNode GetOrScanAsset(
            string guid,
            string unityPath,
            Dictionary<string, VFSBuildAssetNode> graph)
        {
            unityPath = VFSUtility.NormalizeUnityPath(unityPath);
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(unityPath))
                return null;

            if (graph.TryGetValue(guid, out VFSBuildAssetNode existing))
                return existing;

            if (!TryClassifyUnityCategory(unityPath, out VFSBuildAssetCategory category))
                return null;

            ulong fileSize = GetDiskFileSize(unityPath);
            var node = new VFSBuildAssetNode(guid, unityPath, category, fileSize);
            graph.Add(guid, node);

            string[] directDeps = AssetDatabase.GetDependencies(unityPath, recursive: false);
            for (int i = 0; i < directDeps.Length; i++)
            {
                string depPath = VFSUtility.NormalizeUnityPath(directDeps[i]);
                if (string.Equals(depPath, unityPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                string depGuid = AssetDatabase.AssetPathToGUID(depPath);
                if (string.IsNullOrEmpty(depGuid))
                    continue;

                VFSBuildAssetNode depNode = GetOrScanAsset(depGuid, depPath, graph);
                if (depNode != null)
                    node.DirectDependencies.Add(depNode.Guid);
            }

            return node;
        }

        private static bool TryClassifyUnityCategory(string unityPath, out VFSBuildAssetCategory category)
        {
            string ext = Path.GetExtension(unityPath);
            if (string.Equals(ext, ".unity", StringComparison.OrdinalIgnoreCase))
            {
                category = VFSBuildAssetCategory.Scene;
                return true;
            }

            if (!string.IsNullOrEmpty(ext) && IgnoredCompileOnlyExtensions.Contains(ext))
            {
                category = default;
                return false;
            }

            if (!string.IsNullOrEmpty(ext) && CustomShaderExtensions.Contains(ext))
            {
                category = VFSBuildAssetCategory.CustomShader;
                return true;
            }

            Type mainType = AssetDatabase.GetMainAssetTypeAtPath(unityPath);
            if (mainType == null ||
                mainType == typeof(MonoScript) ||
                mainType == typeof(LightingDataAsset) ||
                mainType == typeof(DefaultAsset))
            {
                category = default;
                return false;
            }

            category = VFSBuildAssetCategory.Asset;
            return true;
        }

        private static ulong GetDiskFileSize(string unityPath)
        {
            string fullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, unityPath);
            if (!File.Exists(fullPath))
                return 0;
            return (ulong)new FileInfo(fullPath).Length;
        }
    }
}
