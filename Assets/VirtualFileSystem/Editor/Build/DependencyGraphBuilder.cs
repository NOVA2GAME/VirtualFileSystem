using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Experimental;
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

        // Unity 原生序列化资产（不经 Importer 二进制转码，Library/Artifacts 仅含极小元数据，需按源文件大小估算）
        private static readonly HashSet<string> NativeSerializedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".unity",
            ".prefab",
            ".mat",
            ".asset",
            ".anim",
            ".controller",
            ".overrideController",
            ".playable",
            ".signal",
            ".physicMaterial",
            ".physicsMaterial2D",
            ".mixer",
            ".lighting",
            ".mask",
            ".flare",
            ".terrainlayer",
            ".guiskin",
            ".preset",
            ".shadervariants",
            ".fontsettings"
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

            // RawFile 不经过 Unity 导入转码，最终打包产物即为原文件本身
            ulong fileSize = GetSourceFileSize(unityPath);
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

            ulong fileSize = GetEstimatedAssetSize(guid, unityPath);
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

        /// <summary>
        /// 估算 Unity 资产在当前激活构建平台下的进包前体积：
        /// - 原生序列化资产（.unity/.prefab/.mat/.asset 等）直接取 Assets/ 物理文件大小；
        /// - 经 Importer 转码的资产（贴图、模型、音频、Shader 等）优先读取 Library/Artifacts/ 下的导入产物大小，缺失时安全回退源文件大小。
        /// </summary>
        private static ulong GetEstimatedAssetSize(string guid, string unityPath)
        {
            string ext = Path.GetExtension(unityPath);
            if (!string.IsNullOrEmpty(ext) && NativeSerializedExtensions.Contains(ext))
                return GetSourceFileSize(unityPath);

            if (TryGetImportedArtifactSize(guid, out ulong artifactBytes))
                return artifactBytes;

            return GetSourceFileSize(unityPath);
        }

        private static bool TryGetImportedArtifactSize(string guid, out ulong totalBytes)
        {
            totalBytes = 0;
            if (string.IsNullOrEmpty(guid))
                return false;

            var unityGuid = new GUID(guid);
            if (unityGuid.Empty())
                return false;

            ArtifactID artifactId = AssetDatabaseExperimental.LookupArtifact(new ArtifactKey(unityGuid));
            if (!artifactId.isValid)
                return false;

            if (!AssetDatabaseExperimental.GetArtifactPaths(artifactId, out string[] artifactPaths) ||
                artifactPaths == null ||
                artifactPaths.Length == 0)
            {
                return false;
            }

            ulong sum = 0;
            string projectRoot = VFSEditorPaths.ProjectRootPath;
            for (int i = 0; i < artifactPaths.Length; i++)
            {
                string relPath = artifactPaths[i];
                if (string.IsNullOrEmpty(relPath) ||
                    relPath.EndsWith(".info", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fullPath = Path.IsPathRooted(relPath)
                    ? relPath
                    : Path.Combine(projectRoot, relPath);
                if (File.Exists(fullPath))
                    sum += (ulong)new FileInfo(fullPath).Length;
            }

            if (sum == 0)
                return false;

            totalBytes = sum;
            return true;
        }

        private static ulong GetSourceFileSize(string unityPath)
        {
            string fullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, unityPath);
            if (!File.Exists(fullPath))
                return 0;
            return (ulong)new FileInfo(fullPath).Length;
        }
    }
}
