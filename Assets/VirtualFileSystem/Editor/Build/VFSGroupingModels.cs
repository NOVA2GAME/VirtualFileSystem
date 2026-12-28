using System;
using System.Collections.Generic;

namespace Nova.VFS.Editor
{
    public enum VFSBuildAssetCategory : byte
    {
        Asset = 0,
        Scene = 1,
        RawFile = 2,
        CustomShader = 3
    }

    /// <summary>
    /// 供分包算法消费的纯数据资产节点（与 UnityEditor 解耦，便于单元测试）。
    /// </summary>
    public sealed class VFSBuildAssetNode
    {
        public string Guid { get; }
        /// <summary>
        /// 依赖图与分包器内部唯一键：普通资产/场景/Shader 为 Guid，RawFile 为 "raw:" + Guid，
        /// 允许同一物理文件在构建期同时存在 AB 节点与 RawFile 节点而不冲突。
        /// </summary>
        public string GraphKey => Category == VFSBuildAssetCategory.RawFile ? $"raw:{Guid}" : Guid;
        public string UnityAssetPath { get; }
        public string PhysicalDirectory { get; }
        public VFSBuildAssetCategory Category { get; }
        public ulong FileSizeBytes { get; }

        // 显式放入 VFS 目录树的节点信息（支持同一 GUID 映射到多个 VFS 虚拟路径）
        public bool IsExplicit { get; set; }
        public List<string> VfsPaths { get; } = new List<string>();
        public HashSet<string> MergedFolderVfsPaths { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool HasUnmergedPlacement { get; set; }

        /// <summary>
        /// 仅当该资产的所有显式落点都归属同一个“合并打包”目录时，才合入该目录包；
        /// 若同一 GUID 同时出现在多个位置/多个合并目录，自动独立成包以保证零冗余。
        /// </summary>
        public string SingleMergedFolderVfsPath
        {
            get
            {
                if (HasUnmergedPlacement || MergedFolderVfsPaths.Count != 1)
                    return null;
                foreach (string p in MergedFolderVfsPaths)
                    return p;
                return null;
            }
        }

        public void AddExplicitPlacement(string vfsPath, string mergedFolderVfsPath = null)
        {
            IsExplicit = true;
            string normalized = VFSUtility.NormalizeVfsPath(vfsPath);
            if (!string.IsNullOrEmpty(normalized))
            {
                bool exists = false;
                for (int i = 0; i < VfsPaths.Count; i++)
                {
                    if (string.Equals(VfsPaths[i], normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                    VfsPaths.Add(normalized);
            }

            if (string.IsNullOrEmpty(mergedFolderVfsPath))
                HasUnmergedPlacement = true;
            else
                MergedFolderVfsPaths.Add(VFSUtility.NormalizeVfsPath(mergedFolderVfsPath));
        }

        /// <summary>
        /// 直接依赖资产 GUID 列表（不含自身）。
        /// </summary>
        public HashSet<string> DirectDependencies { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public VFSBuildAssetNode(
            string guid,
            string unityAssetPath,
            VFSBuildAssetCategory category,
            ulong fileSizeBytes)
        {
            Guid = guid ?? throw new ArgumentNullException(nameof(guid));
            UnityAssetPath = VFSUtility.NormalizeUnityPath(unityAssetPath);
            Category = category;
            FileSizeBytes = fileSizeBytes;

            int lastSlash = UnityAssetPath.LastIndexOf('/');
            PhysicalDirectory = lastSlash > 0 ? UnityAssetPath.Substring(0, lastSlash) : "Assets";
        }
    }

    public sealed class VFSGroupingOptions
    {
        public ulong LargeSharedAssetThresholdBytes { get; set; } = 2UL * 1024UL * 1024UL;
        public ulong TinyLeafBucketThresholdBytes { get; set; } = 512UL * 1024UL;
        public int TinyLeafBucketCount { get; set; } = 8;

        /// <summary>
        /// 触发超大场景独占纯叶子二次拆分的场景独占内联预估体积阈值（默认 64MB；设为 0 关闭二次拆分）。
        /// </summary>
        public ulong SceneExclusiveSplitThresholdBytes { get; set; } = 64UL * 1024UL * 1024UL;

        /// <summary>
        /// 超大场景内单个独占纯叶子资产独立成包的预估体积阈值（默认 16MB；设为 0 不单独抽离大单文件）。
        /// </summary>
        public ulong SceneExclusiveLargeAssetThresholdBytes { get; set; } = 16UL * 1024UL * 1024UL;

        /// <summary>
        /// 超大场景内按物理目录聚包时的最小目录总重下限（默认 2MB；低于此值的碎目录保留场景内联防碎包）。
        /// </summary>
        public ulong SceneExclusiveMinDirBytes { get; set; } = 2UL * 1024UL * 1024UL;

        /// <summary>
        /// 超大场景内单个物理目录总重上限（默认 128MB；达到此值的超重目录自动按 GUID 确定性拆入固定子桶防巨型目录包）。
        /// </summary>
        public ulong SceneExclusiveMaxDirBytes { get; set; } = 128UL * 1024UL * 1024UL;

        /// <summary>
        /// 超重独占物理目录拆分时的固定确定性子桶数量（默认 8 桶；≤ 1 时不分子桶）。
        /// </summary>
        public int SceneExclusiveLargeDirBucketCount { get; set; } = 8;
    }

    public sealed class PlannedPackage
    {
        public string PackageName { get; }
        public VFSPackageType PackageType { get; }
        public bool IsResident { get; set; }
        public string GroupingTag { get; set; }
        public List<VFSBuildAssetNode> Assets { get; } = new List<VFSBuildAssetNode>();
        public List<VFSBuildAssetNode> InlinedImplicitAssets { get; } = new List<VFSBuildAssetNode>();
        public HashSet<string> DirectDependencies { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public ulong EstimatedSourceBytes
        {
            get
            {
                ulong sum = 0;
                for (int i = 0; i < Assets.Count; i++)
                    sum += Assets[i].FileSizeBytes;
                for (int i = 0; i < InlinedImplicitAssets.Count; i++)
                    sum += InlinedImplicitAssets[i].FileSizeBytes;
                return sum;
            }
        }

        public PlannedPackage(string packageName, VFSPackageType packageType, string groupingTag)
        {
            PackageName = packageName;
            PackageType = packageType;
            GroupingTag = groupingTag;
        }
    }

    public sealed class VFSGroupingResult
    {
        public List<PlannedPackage> Packages { get; } = new List<PlannedPackage>();
        public List<VFSAssetInfo> ExplicitAssets { get; } = new List<VFSAssetInfo>();
        public List<VFSExternalStrongRefIssue> ExternalStrongRefIssues { get; } = new List<VFSExternalStrongRefIssue>();
        public int BrokenCycleCount { get; set; }
        public int MergedAssetCycleCount { get; set; }
        public int TinyLeafBucketedAssetCount { get; set; }
        public int SceneExclusiveSplitPackageCount { get; set; }
        public int SceneExclusiveSplitAssetCount { get; set; }
    }
}
