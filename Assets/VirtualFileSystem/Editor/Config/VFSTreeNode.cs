using System;
using System.Collections.Generic;

namespace Nova.VFS.Editor
{
    public enum VFSNodeType : byte
    {
        Root = 0,
        Disk = 1,
        VirtualFolder = 2,
        ReferenceFolder = 3,
        ReferenceSubFolder = 4,
        Asset = 5,
        Scene = 6,
        RawFile = 7
    }

    /// <summary>
    /// 针对 Unity 可原生导入资产的单文件 Raw 导出模式（DefaultAsset 自动锁定为 RawOnly）：
    /// - Asset：仅作为 Unity 资产进 AB（默认）
    /// - RawOnly：仅按原始字节导出为 RawFile，不进 AB（自动忽略所在目录 MergeBundle）
    /// - AssetAndRaw：正常进 AB（参与 MergeBundle）并额外冗余导出一份 RawFile，同路径/GUID 双 API 同时可读
    /// </summary>
    public enum VFSRawMode : byte
    {
        Asset = 0,
        RawOnly = 1,
        AssetAndRaw = 2
    }

    /// <summary>
    /// VFS 编辑器虚拟目录树节点。
    /// 支持 Disk（虚拟磁盘，独立分文件防协作冲突）、VirtualFolder 与 ReferenceFolder 自动同步，
    /// 文件夹节点支持可选“整目录合并为一包”标记。
    /// </summary>
    public sealed class VFSTreeNode
    {
        public int Id { get; set; }
        public VFSNodeType NodeType { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Guid { get; set; } = string.Empty;
        public string UnityAssetPath { get; set; } = string.Empty;
        public bool MergeFolderIntoBundle { get; set; }
        public VFSRawMode RawMode { get; set; }
        public bool IsFromReferenceFolder { get; set; }

        // 校验状态（仅内存展示，不持久化）
        public bool HasNameConflict { get; set; }
        public bool IsMissingAsset { get; set; }

        public VFSTreeNode Parent { get; private set; }
        public List<VFSTreeNode> Children { get; } = new List<VFSTreeNode>();

        public bool IsBuiltInDefaultDisk =>
            NodeType == VFSNodeType.Disk &&
            string.Equals(Name, VFSEditorPaths.DefaultDiskName, StringComparison.OrdinalIgnoreCase);

        public bool IsFolder =>
            NodeType == VFSNodeType.Root ||
            NodeType == VFSNodeType.Disk ||
            NodeType == VFSNodeType.VirtualFolder ||
            NodeType == VFSNodeType.ReferenceFolder ||
            NodeType == VFSNodeType.ReferenceSubFolder;

        public bool IsLeafAsset =>
            NodeType == VFSNodeType.Asset ||
            NodeType == VFSNodeType.Scene ||
            NodeType == VFSNodeType.RawFile;

        public bool CanAcceptManualChildren =>
            NodeType == VFSNodeType.Disk ||
            NodeType == VFSNodeType.VirtualFolder;

        public bool CanToggleFolderMerge =>
            NodeType == VFSNodeType.Disk ||
            NodeType == VFSNodeType.VirtualFolder ||
            NodeType == VFSNodeType.ReferenceFolder ||
            NodeType == VFSNodeType.ReferenceSubFolder;

        /// <summary>
        /// Unity 无法原生导入的文件（DefaultAsset，如 .bin/.dat/.db 等），自动锁定为 RawOnly。
        /// </summary>
        public bool IsAutoRaw => NodeType == VFSNodeType.RawFile;

        /// <summary>
        /// 是否允许用户在右键菜单配置三态 RawMode（仅非 Missing 的 Unity 原生资产节点支持，含引用文件夹下节点）。
        /// </summary>
        public bool CanConfigureRawMode => NodeType == VFSNodeType.Asset && !IsMissingAsset;

        public VFSRawMode EffectiveRawMode =>
            NodeType == VFSNodeType.RawFile
                ? VFSRawMode.RawOnly
                : NodeType == VFSNodeType.Asset
                    ? RawMode
                    : VFSRawMode.Asset;

        public bool ExportsRawFile =>
            NodeType == VFSNodeType.RawFile ||
            (NodeType == VFSNodeType.Asset && (RawMode == VFSRawMode.RawOnly || RawMode == VFSRawMode.AssetAndRaw));

        public bool ExportsUnityAsset =>
            NodeType == VFSNodeType.Asset && RawMode != VFSRawMode.RawOnly;

        public VFSTreeNode(int id, VFSNodeType nodeType, string name)
        {
            Id = id;
            NodeType = nodeType;
            Name = name ?? string.Empty;
        }

        public void AddChild(VFSTreeNode child)
        {
            if (child == null || ReferenceEquals(child, this))
                return;

            child.Parent?.Children.Remove(child);
            child.Parent = this;
            Children.Add(child);
        }

        public void RemoveFromParent()
        {
            Parent?.Children.Remove(this);
            Parent = null;
        }

        /// <summary>
        /// 获取从 Disk 名开始的完整 VFS 逻辑路径（不含扩展名）。
        /// </summary>
        public string GetVfsPath()
        {
            if (NodeType == VFSNodeType.Root)
                return string.Empty;

            var segments = new Stack<string>();
            VFSTreeNode current = this;
            while (current != null && current.NodeType != VFSNodeType.Root)
            {
                segments.Push(current.Name);
                current = current.Parent;
            }
            return string.Join("/", segments);
        }

        /// <summary>
        /// 查找包含当前节点的最近“整目录合并为一包”祖先目录路径；若未开启则返回 null。
        /// </summary>
        public string GetMergedFolderVfsPath()
        {
            VFSTreeNode current = IsFolder ? this : Parent;
            while (current != null && current.NodeType != VFSNodeType.Root)
            {
                if (current.MergeFolderIntoBundle)
                    return current.GetVfsPath();
                current = current.Parent;
            }
            return null;
        }

        public VFSTreeNode GetOwningDisk()
        {
            VFSTreeNode current = this;
            while (current != null && current.NodeType != VFSNodeType.Root)
            {
                if (current.NodeType == VFSNodeType.Disk)
                    return current;
                current = current.Parent;
            }
            return null;
        }

        public bool IsDescendantOf(VFSTreeNode possibleAncestor)
        {
            VFSTreeNode current = Parent;
            while (current != null)
            {
                if (ReferenceEquals(current, possibleAncestor))
                    return true;
                current = current.Parent;
            }
            return false;
        }

        public void SortChildrenRecursive()
        {
            Children.Sort((a, b) =>
            {
                if (a.IsBuiltInDefaultDisk != b.IsBuiltInDefaultDisk)
                    return a.IsBuiltInDefaultDisk ? -1 : 1;
                if (a.IsFolder != b.IsFolder)
                    return a.IsFolder ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            for (int i = 0; i < Children.Count; i++)
                Children[i].SortChildrenRecursive();
        }

        public void CollectLeafAssets(List<VFSTreeNode> output)
        {
            if (IsLeafAsset)
                output.Add(this);

            for (int i = 0; i < Children.Count; i++)
                Children[i].CollectLeafAssets(output);
        }

        /// <summary>
        /// 深拷贝当前节点及子树（用于复制/粘贴/创建副本）。
        /// 若拷贝的是 ReferenceFolder 下的子节点，自动转为独立的手动节点以便粘贴到虚拟目录。
        /// </summary>
        public VFSTreeNode CloneSubtree(Func<int> idAllocator, bool convertRefChildToManual = true)
        {
            VFSNodeType clonedType = NodeType;
            bool clonedFromRef = IsFromReferenceFolder;
            if (convertRefChildToManual && IsFromReferenceFolder)
            {
                clonedFromRef = false;
                if (clonedType == VFSNodeType.ReferenceSubFolder)
                    clonedType = VFSNodeType.ReferenceFolder;
            }

            var clone = new VFSTreeNode(idAllocator(), clonedType, Name)
            {
                Guid = Guid,
                UnityAssetPath = UnityAssetPath,
                MergeFolderIntoBundle = MergeFolderIntoBundle,
                RawMode = RawMode,
                IsFromReferenceFolder = clonedFromRef
            };

            // ReferenceFolder 会从 AssetDatabase 重扫，仅保留普通子节点的递归深拷贝
            if (clonedType != VFSNodeType.ReferenceFolder)
            {
                for (int i = 0; i < Children.Count; i++)
                    clone.AddChild(Children[i].CloneSubtree(idAllocator, convertRefChildToManual));
            }

            return clone;
        }

        /// <summary>
        /// 检测全树同目录重名冲突（不区分大小写），返回冲突数量。
        /// </summary>
        public int ValidateTreeConflicts()
        {
            int conflictCount = 0;
            ValidateNodeRecursive(this, ref conflictCount);
            return conflictCount;
        }

        private static void ValidateNodeRecursive(VFSTreeNode node, ref int conflictCount)
        {
            var seen = new Dictionary<string, VFSTreeNode>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < node.Children.Count; i++)
            {
                VFSTreeNode child = node.Children[i];
                child.HasNameConflict = false;
                string key = (child.Name ?? string.Empty).Trim();

                if (seen.TryGetValue(key, out VFSTreeNode existing))
                {
                    if (!existing.HasNameConflict)
                    {
                        existing.HasNameConflict = true;
                        conflictCount++;
                    }
                    child.HasNameConflict = true;
                    conflictCount++;
                }
                else
                {
                    seen.Add(key, child);
                }

                ValidateNodeRecursive(child, ref conflictCount);
            }
        }
    }
}
