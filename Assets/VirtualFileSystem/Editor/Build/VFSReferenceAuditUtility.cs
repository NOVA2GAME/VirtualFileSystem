using System;
using System.Collections.Generic;
using UnityEditor;

namespace Nova.VFS.Editor
{
    public readonly struct VFSExternalStrongRefIssue
    {
        public string SourceKind { get; }
        public string SourceUnityPath { get; }
        public string ReferencedVfsUnityPath { get; }
        public string ReferencedVfsGuid { get; }
        public bool IsExplicitVfsAsset { get; }

        public VFSExternalStrongRefIssue(
            string sourceKind,
            string sourceUnityPath,
            string referencedVfsUnityPath,
            string referencedVfsGuid,
            bool isExplicitVfsAsset)
        {
            SourceKind = sourceKind;
            SourceUnityPath = sourceUnityPath;
            ReferencedVfsUnityPath = referencedVfsUnityPath;
            ReferencedVfsGuid = referencedVfsGuid;
            IsExplicitVfsAsset = isExplicitVfsAsset;
        }
    }

    /// <summary>
    /// 外部强引用交叉检测（仅告警，不修改业务资产）：
    /// 扫描 BuildSettings 启用的随包场景与 Assets/**/Resources/ 下的资产依赖链，
    /// 发现其强引用了 VFS 管理的资产时给出明确告警，避免首包冗余与热更失效。
    /// </summary>
    public static class VFSReferenceAuditUtility
    {
        public static List<VFSExternalStrongRefIssue> ScanExternalStrongReferences(
            IReadOnlyDictionary<string, VFSBuildAssetNode> vfsAssetGraph)
        {
            var issues = new List<VFSExternalStrongRefIssue>();
            if (vfsAssetGraph == null || vfsAssetGraph.Count == 0)
                return issues;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. 扫描 EditorBuildSettings 中启用的首包场景
            EditorBuildSettingsScene[] buildScenes = EditorBuildSettings.scenes;
            for (int i = 0; i < buildScenes.Length; i++)
            {
                EditorBuildSettingsScene scene = buildScenes[i];
                if (!scene.enabled || string.IsNullOrEmpty(scene.path))
                    continue;

                string scenePath = VFSUtility.NormalizeUnityPath(scene.path);
                ScanSourcePath("BuildSettings Scene", scenePath, vfsAssetGraph, seen, issues);
            }

            // 2. 扫描 Assets/**/Resources/ 下的随包资源
            string[] allPaths = AssetDatabase.GetAllAssetPaths();
            for (int i = 0; i < allPaths.Length; i++)
            {
                string path = VFSUtility.NormalizeUnityPath(allPaths[i]);
                if (!path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (path.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (AssetDatabase.IsValidFolder(path))
                    continue;

                ScanSourcePath("Resources", path, vfsAssetGraph, seen, issues);
            }

            issues.Sort((a, b) =>
            {
                int cmp = string.Compare(a.SourceKind, b.SourceKind, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.SourceUnityPath, b.SourceUnityPath, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                return string.Compare(a.ReferencedVfsUnityPath, b.ReferencedVfsUnityPath, StringComparison.OrdinalIgnoreCase);
            });

            return issues;
        }

        private static void ScanSourcePath(
            string sourceKind,
            string sourcePath,
            IReadOnlyDictionary<string, VFSBuildAssetNode> vfsAssetGraph,
            HashSet<string> seen,
            List<VFSExternalStrongRefIssue> issues)
        {
            string[] deps = AssetDatabase.GetDependencies(sourcePath, recursive: true);
            for (int i = 0; i < deps.Length; i++)
            {
                string depPath = VFSUtility.NormalizeUnityPath(deps[i]);
                string depGuid = AssetDatabase.AssetPathToGUID(depPath);
                if (string.IsNullOrEmpty(depGuid))
                    continue;

                if (!vfsAssetGraph.TryGetValue(depGuid, out VFSBuildAssetNode vfsNode))
                    continue;

                string dedupeKey = $"{sourceKind}|{sourcePath}|{depGuid}";
                if (!seen.Add(dedupeKey))
                    continue;

                issues.Add(new VFSExternalStrongRefIssue(
                    sourceKind,
                    sourcePath,
                    vfsNode.UnityAssetPath,
                    vfsNode.Guid,
                    vfsNode.IsExplicit));
            }
        }
    }
}
