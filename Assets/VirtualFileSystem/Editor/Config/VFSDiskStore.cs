using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 负责读写 Assets/VFS/*.xml 虚拟磁盘（Disk）配置，并自动同步 ReferenceFolder 物理目录内容。
    /// 每个 Disk 独立对应一个扁平 Depth 列表 XML 文件，避免多人协作 SVN 冲突。
    /// </summary>
    public static class VFSDiskStore
    {
        private sealed class Utf8StringWriter : StringWriter
        {
            public Utf8StringWriter(StringBuilder sb) : base(sb) { }
            public override Encoding Encoding => new UTF8Encoding(false);
        }

        private static int nextNodeId = 1;
        private static VFSTreeNode cachedRoot;
        private static readonly HashSet<string> KnownDiskFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, List<VFSTreeNode>> NodesByGuid =
            new Dictionary<string, List<VFSTreeNode>>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> TrackedUnityPaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> TrackedFolderGuids =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> ReferenceFolderPrefixes = new List<string>();
        internal static bool SuppressNextPostprocessReload { get; set; }

        public static VFSTreeNode Root
        {
            get
            {
                if (cachedRoot == null)
                    cachedRoot = LoadAll();
                return cachedRoot;
            }
        }

        public static int AllocateId() => nextNodeId++;

        public static VFSTreeNode LoadAll()
        {
            nextNodeId = 1;
            var root = new VFSTreeNode(0, VFSNodeType.Root, "Root");
            KnownDiskFileNames.Clear();

            string dir = VFSEditorPaths.ConfigDirectoryFullPath;
            if (Directory.Exists(dir))
            {
                string[] files = Directory.GetFiles(dir, "*.xml", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < files.Length; i++)
                {
                    string fileName = Path.GetFileName(files[i]);
                    try
                    {
                        VFSTreeNode disk = LoadDiskXml(files[i]);
                        if (disk != null)
                        {
                            root.AddChild(disk);
                            KnownDiskFileNames.Add(fileName);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[VFS] 读取虚拟磁盘文件失败 '{files[i]}': {ex.Message}");
                    }
                }
            }

            SyncWithAssetDatabase(root);
            root.SortChildrenRecursive();
            root.ValidateTreeConflicts();
            RebuildGuidIndex(root);
            cachedRoot = root;
            NotifyEditorsChanged(notifyBrowsers: true);
            return root;
        }

        public static void SaveAll(VFSTreeNode root = null)
        {
            root = root ?? Root;
            cachedRoot = root;
            string dir = VFSEditorPaths.ConfigDirectoryFullPath;
            Directory.CreateDirectory(dir);

            bool anyFileChanged = false;
            var currentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < root.Children.Count; i++)
            {
                VFSTreeNode disk = root.Children[i];
                if (disk.NodeType != VFSNodeType.Disk)
                    continue;

                string safeFileName = SanitizeFileName(disk.Name) + ".xml";
                string fullPath = VFSEditorPaths.GetDiskXmlFullPath(safeFileName);
                if (SaveDiskXmlIfChanged(disk, fullPath))
                    anyFileChanged = true;
                currentFiles.Add(safeFileName);
            }

            // 删除已移除或改名的旧 Disk XML 文件
            foreach (string oldFile in KnownDiskFileNames)
            {
                if (currentFiles.Contains(oldFile))
                    continue;

                string oldFullPath = VFSEditorPaths.GetDiskXmlFullPath(oldFile);
                if (File.Exists(oldFullPath))
                {
                    AssetDatabase.DeleteAsset(VFSEditorPaths.GetDiskXmlAssetPath(oldFile));
                    anyFileChanged = true;
                }
            }

            KnownDiskFileNames.Clear();
            foreach (string f in currentFiles)
                KnownDiskFileNames.Add(f);

            RebuildGuidIndex(root);
            if (anyFileChanged)
            {
                SuppressNextPostprocessReload = true;
                AssetDatabase.Refresh();
            }

            NotifyEditorsChanged(notifyBrowsers: false);
        }

        /// <summary>
        /// 刷新普通资源的最新路径/名称/类型，并重新扫描所有 ReferenceFolder 的子目录内容。
        /// </summary>
        public static bool SyncWithAssetDatabase(VFSTreeNode root = null)
        {
            root = root ?? Root;
            bool changed = false;
            SyncNodeRecursive(root, ref changed);
            root.SortChildrenRecursive();
            root.ValidateTreeConflicts();
            RebuildGuidIndex(root);
            return changed;
        }

        /// <summary>
        /// 获取当前全部虚拟磁盘节点（按当前目录树排序）。
        /// </summary>
        public static List<VFSTreeNode> GetDisks(VFSTreeNode root = null)
        {
            root = root ?? Root;
            var disks = new List<VFSTreeNode>(root.Children.Count);
            for (int i = 0; i < root.Children.Count; i++)
            {
                if (root.Children[i].NodeType == VFSNodeType.Disk)
                    disks.Add(root.Children[i]);
            }
            return disks;
        }

        /// <summary>
        /// 判断在目标磁盘下以指定模式添加某资产时，是否会命中子树内已有 GUID 节点并触发 AssetAndRaw 升级。
        /// </summary>
        public static bool WillUpgradeExistingAssetInDisk(VFSTreeNode targetDisk, string guid, VFSRawMode? requestedRawMode)
        {
            if (targetDisk == null || targetDisk.NodeType != VFSNodeType.Disk || string.IsNullOrWhiteSpace(guid))
                return false;

            var matched = new List<VFSTreeNode>();
            CollectNodesByGuidRecursive(targetDisk, guid.Trim(), matched);
            if (matched.Count == 0)
                return false;

            bool wantsRaw = requestedRawMode.HasValue && requestedRawMode.Value != VFSRawMode.Asset;
            for (int i = 0; i < matched.Count; i++)
            {
                VFSTreeNode node = matched[i];
                if (wantsRaw)
                {
                    if (node.ExportsRawFile)
                        return false;
                }
                else
                {
                    if (node.ExportsUnityAsset || node.NodeType == VFSNodeType.Scene)
                        return false;
                }
            }

            for (int i = 0; i < matched.Count; i++)
            {
                VFSTreeNode node = matched[i];
                if (node.NodeType != VFSNodeType.Asset)
                    continue;

                if (wantsRaw && node.RawMode == VFSRawMode.Asset)
                    return true;
                if (!wantsRaw && node.RawMode == VFSRawMode.RawOnly)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 将资产添加到指定虚拟磁盘：
        /// - 若该磁盘子树中已存在同 GUID 节点（含子目录与 ReferenceFolder 子节点），按需直接升级其 RawMode 为 AssetAndRaw（避免同盘重复挂载）；
        /// - 否则在目标磁盘根目录新增节点（严格保留真实资产名，如存在同级重名则由冲突校验标红提示）。
        /// </summary>
        public static bool AddAssetToDisk(string diskName, string unityAssetPath, VFSRawMode? requestedRawMode = null)
        {
            if (string.IsNullOrWhiteSpace(diskName))
                return false;

            unityAssetPath = VFSUtility.NormalizeUnityPath(unityAssetPath);
            if (string.IsNullOrEmpty(unityAssetPath) || !unityAssetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                return false;

            string guid = AssetDatabase.AssetPathToGUID(unityAssetPath);
            if (string.IsNullOrEmpty(guid))
                return false;

            VFSTreeNode root = Root;
            VFSTreeNode targetDisk = FindDiskByName(root, diskName.Trim());
            if (targetDisk == null)
                return false;

            var existingNodes = new List<VFSTreeNode>();
            CollectNodesByGuidRecursive(targetDisk, guid, existingNodes);
            if (existingNodes.Count > 0)
            {
                bool wantsRaw = requestedRawMode.HasValue && requestedRawMode.Value != VFSRawMode.Asset;
                for (int i = 0; i < existingNodes.Count; i++)
                {
                    if (wantsRaw && existingNodes[i].ExportsRawFile)
                        return true;
                    if (!wantsRaw && (existingNodes[i].ExportsUnityAsset || existingNodes[i].NodeType == VFSNodeType.Scene))
                        return true;
                }

                bool upgraded = false;
                for (int i = 0; i < existingNodes.Count; i++)
                {
                    VFSTreeNode existing = existingNodes[i];
                    if (existing.NodeType != VFSNodeType.Asset)
                        continue;

                    if (wantsRaw && existing.RawMode == VFSRawMode.Asset)
                    {
                        existing.RawMode = VFSRawMode.AssetAndRaw;
                        upgraded = true;
                    }
                    else if (!wantsRaw && existing.RawMode == VFSRawMode.RawOnly)
                    {
                        existing.RawMode = VFSRawMode.AssetAndRaw;
                        upgraded = true;
                    }
                }

                if (upgraded)
                {
                    SaveAll(root);
                    NotifyEditorsChanged(notifyBrowsers: true);
                }
                return true;
            }

            VFSTreeNode created = CreateNodeFromUnityPath(unityAssetPath, isFromReferenceFolder: false);
            if (created == null)
                return false;

            if (created.NodeType == VFSNodeType.Asset && requestedRawMode.HasValue)
                created.RawMode = requestedRawMode.Value;

            targetDisk.AddChild(created);
            root.SortChildrenRecursive();
            root.ValidateTreeConflicts();
            SaveAll(root);
            NotifyEditorsChanged(notifyBrowsers: true);
            return true;
        }

        private static VFSTreeNode FindDiskByName(VFSTreeNode root, string diskName)
        {
            if (root == null || string.IsNullOrEmpty(diskName))
                return null;

            for (int i = 0; i < root.Children.Count; i++)
            {
                VFSTreeNode child = root.Children[i];
                if (child.NodeType == VFSNodeType.Disk &&
                    string.Equals(child.Name, diskName, StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }
            return null;
        }

        private static void CollectNodesByGuidRecursive(VFSTreeNode node, string guid, List<VFSTreeNode> output)
        {
            if (node == null)
                return;

            if (node.IsLeafAsset && string.Equals(node.Guid, guid, StringComparison.OrdinalIgnoreCase))
                output.Add(node);

            for (int i = 0; i < node.Children.Count; i++)
                CollectNodesByGuidRecursive(node.Children[i], guid, output);
        }

        internal static void NotifyEditorsChanged(bool notifyBrowsers)
        {
            if (notifyBrowsers)
            {
                VFSBrowser[] browsers = Resources.FindObjectsOfTypeAll<VFSBrowser>();
                for (int i = 0; i < browsers.Length; i++)
                    browsers[i].NotifyExternalTreeChanged();
            }

            InternalEditorUtility.RepaintAllViews();
        }

        /// <summary>
        /// 判定 Unity 是否无法原生导入该文件（DefaultAsset 或无主资产类型，如 .bin/.dat/.db/.zip/.pak）。
        /// 这类文件无法进 AssetBundle，自动锁定为 RawFile。
        /// </summary>
        public static bool IsAutoRawAsset(string unityAssetPath)
        {
            if (string.IsNullOrEmpty(unityAssetPath) ||
                unityAssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
                AssetDatabase.IsValidFolder(unityAssetPath))
            {
                return false;
            }

            Type mainType = AssetDatabase.GetMainAssetTypeAtPath(unityAssetPath);
            return mainType == null || mainType == typeof(DefaultAsset);
        }

        public static VFSNodeType ClassifyAssetType(string unityAssetPath)
        {
            if (string.IsNullOrEmpty(unityAssetPath))
                return VFSNodeType.Asset;

            if (unityAssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                return VFSNodeType.Scene;

            if (IsAutoRawAsset(unityAssetPath))
                return VFSNodeType.RawFile;

            return VFSNodeType.Asset;
        }

        public static bool HasGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            return NodesByGuid.ContainsKey(guid.Trim());
        }

        public static bool HasRawGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            if (!NodesByGuid.TryGetValue(guid.Trim(), out List<VFSTreeNode> list))
                return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].ExportsRawFile)
                    return true;
            }
            return false;
        }

        public static bool HasUnityAssetGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            if (!NodesByGuid.TryGetValue(guid.Trim(), out List<VFSTreeNode> list))
                return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].ExportsUnityAsset)
                    return true;
            }
            return false;
        }

        public static bool HasSceneGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            if (!NodesByGuid.TryGetValue(guid.Trim(), out List<VFSTreeNode> list))
                return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].NodeType == VFSNodeType.Scene)
                    return true;
            }
            return false;
        }

        public static bool TryFindNodeByGuid(string guid, out VFSTreeNode node)
        {
            node = null;
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            if (NodesByGuid.TryGetValue(guid.Trim(), out List<VFSTreeNode> list) && list.Count > 0)
            {
                node = list[0];
                return true;
            }
            return false;
        }

        public static bool TryFindNodesByGuid(string guid, out IReadOnlyList<VFSTreeNode> nodes)
        {
            nodes = null;
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            _ = Root;
            if (NodesByGuid.TryGetValue(guid.Trim(), out List<VFSTreeNode> list) && list.Count > 0)
            {
                nodes = list;
                return true;
            }
            return false;
        }

        public static bool TryFindNodeByVfsPath(string vfsPath, out VFSTreeNode node)
        {
            node = null;
            string normalized = VFSUtility.NormalizeVfsPath(vfsPath);
            if (string.IsNullOrEmpty(normalized))
                return false;

            string[] segments = normalized.Split('/');
            VFSTreeNode current = Root;
            for (int i = 0; i < segments.Length; i++)
            {
                VFSTreeNode matched = null;
                for (int c = 0; c < current.Children.Count; c++)
                {
                    if (string.Equals(current.Children[c].Name, segments[i], StringComparison.OrdinalIgnoreCase))
                    {
                        matched = current.Children[c];
                        break;
                    }
                }
                if (matched == null)
                    return false;
                current = matched;
            }

            node = current;
            return true;
        }

        public static VFSTreeNode CreateNodeFromUnityPath(string unityAssetPath, bool isFromReferenceFolder)
        {
            unityAssetPath = VFSUtility.NormalizeUnityPath(unityAssetPath);
            string guid = AssetDatabase.AssetPathToGUID(unityAssetPath);
            if (string.IsNullOrEmpty(guid))
                return null;

            if (AssetDatabase.IsValidFolder(unityAssetPath))
            {
                string folderName = Path.GetFileName(unityAssetPath);
                var folderNode = new VFSTreeNode(
                    AllocateId(),
                    isFromReferenceFolder ? VFSNodeType.ReferenceSubFolder : VFSNodeType.ReferenceFolder,
                    folderName)
                {
                    Guid = guid,
                    UnityAssetPath = unityAssetPath,
                    IsFromReferenceFolder = isFromReferenceFolder
                };
                PopulateReferenceFolderChildren(folderNode);
                return folderNode;
            }

            string assetName = Path.GetFileNameWithoutExtension(unityAssetPath);
            VFSNodeType kind = ClassifyAssetType(unityAssetPath);
            return new VFSTreeNode(AllocateId(), kind, assetName)
            {
                Guid = guid,
                UnityAssetPath = unityAssetPath,
                IsFromReferenceFolder = isFromReferenceFolder
            };
        }

        private static void SyncNodeRecursive(VFSTreeNode node, ref bool changed)
        {
            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                VFSTreeNode child = node.Children[i];
                if (child.NodeType == VFSNodeType.ReferenceFolder)
                {
                    string resolvedPath = AssetDatabase.GUIDToAssetPath(child.Guid);
                    if (string.IsNullOrEmpty(resolvedPath) || !AssetDatabase.IsValidFolder(resolvedPath))
                    {
                        child.IsMissingAsset = true;
                        child.UnityAssetPath = string.Empty;
                        child.Name = FormatMissingDisplayName(child.Guid);
                        child.Children.Clear();
                        continue;
                    }

                    child.IsMissingAsset = false;
                    resolvedPath = VFSUtility.NormalizeUnityPath(resolvedPath);
                    if (!string.Equals(child.UnityAssetPath, resolvedPath, StringComparison.Ordinal))
                    {
                        child.UnityAssetPath = resolvedPath;
                        changed = true;
                    }

                    // ReferenceFolder 严格跟随物理文件夹名，不允许别名
                    string realFolderName = Path.GetFileName(resolvedPath);
                    if (!string.Equals(child.Name, realFolderName, StringComparison.Ordinal))
                    {
                        child.Name = realFolderName;
                        changed = true;
                    }

                    if (SyncReferenceFolderChildren(child))
                        changed = true;
                    continue;
                }

                if (child.IsLeafAsset && !child.IsFromReferenceFolder)
                {
                    string resolvedPath = AssetDatabase.GUIDToAssetPath(child.Guid);
                    if (string.IsNullOrEmpty(resolvedPath) || AssetDatabase.IsValidFolder(resolvedPath))
                    {
                        child.IsMissingAsset = true;
                        child.UnityAssetPath = string.Empty;
                        child.Name = FormatMissingDisplayName(child.Guid);
                        continue;
                    }

                    child.IsMissingAsset = false;
                    resolvedPath = VFSUtility.NormalizeUnityPath(resolvedPath);
                    if (!string.Equals(child.UnityAssetPath, resolvedPath, StringComparison.Ordinal))
                    {
                        child.UnityAssetPath = resolvedPath;
                        changed = true;
                    }

                    // VFS 资产名严格与真实资产文件名同步，避免歧义
                    string realAssetName = Path.GetFileNameWithoutExtension(resolvedPath);
                    if (!string.Equals(child.Name, realAssetName, StringComparison.Ordinal))
                    {
                        child.Name = realAssetName;
                        changed = true;
                    }

                    VFSNodeType expectedKind = ClassifyAssetType(resolvedPath);
                    if (child.NodeType != expectedKind)
                    {
                        child.NodeType = expectedKind;
                        changed = true;
                    }
                    continue;
                }

                SyncNodeRecursive(child, ref changed);
            }
        }

        private static void PopulateReferenceFolderChildren(VFSTreeNode folderNode)
        {
            folderNode.Children.Clear();
            string fullDir = Path.Combine(VFSEditorPaths.ProjectRootPath, folderNode.UnityAssetPath);
            if (!Directory.Exists(fullDir))
                return;

            string[] subDirs = Directory.GetDirectories(fullDir);
            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < subDirs.Length; i++)
            {
                string subAssetPath = ToUnityAssetPath(subDirs[i]);
                VFSTreeNode subNode = CreateNodeFromUnityPath(subAssetPath, isFromReferenceFolder: true);
                if (subNode != null)
                    folderNode.AddChild(subNode);
            }

            string[] files = Directory.GetFiles(fullDir);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                if (files[i].EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;

                string fileAssetPath = ToUnityAssetPath(files[i]);
                VFSTreeNode fileNode = CreateNodeFromUnityPath(fileAssetPath, isFromReferenceFolder: true);
                if (fileNode != null)
                    folderNode.AddChild(fileNode);
            }
        }

        private static bool SyncReferenceFolderChildren(VFSTreeNode folderNode)
        {
            // 保留引用子文件夹上可能配置的 MergeFolderIntoBundle 标记，以及单文件上配置的稀疏 RawMode 标记
            var savedMergeFlags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var savedRawModes = new Dictionary<string, VFSRawMode>(StringComparer.OrdinalIgnoreCase);
            CollectReferenceOverrides(folderNode, savedMergeFlags, savedRawModes);

            int oldCount = CountDescendants(folderNode);
            PopulateReferenceFolderChildren(folderNode);
            RestoreReferenceOverrides(folderNode, savedMergeFlags, savedRawModes);
            int newCount = CountDescendants(folderNode);
            return oldCount != newCount;
        }

        private static void CollectReferenceOverrides(
            VFSTreeNode node,
            Dictionary<string, bool> mergeFlags,
            Dictionary<string, VFSRawMode> rawModes)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                VFSTreeNode child = node.Children[i];
                if (child.IsFolder && !string.IsNullOrEmpty(child.Guid) && child.MergeFolderIntoBundle)
                    mergeFlags[child.Guid] = true;
                else if (child.NodeType == VFSNodeType.Asset && !string.IsNullOrEmpty(child.Guid) && child.RawMode != VFSRawMode.Asset)
                    rawModes[child.Guid] = child.RawMode;

                CollectReferenceOverrides(child, mergeFlags, rawModes);
            }
        }

        private static void RestoreReferenceOverrides(
            VFSTreeNode node,
            Dictionary<string, bool> mergeFlags,
            Dictionary<string, VFSRawMode> rawModes)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                VFSTreeNode child = node.Children[i];
                if (child.IsFolder && !string.IsNullOrEmpty(child.Guid) && mergeFlags.ContainsKey(child.Guid))
                    child.MergeFolderIntoBundle = true;
                else if (child.NodeType == VFSNodeType.Asset && !string.IsNullOrEmpty(child.Guid) && rawModes.TryGetValue(child.Guid, out VFSRawMode mode))
                    child.RawMode = mode;

                RestoreReferenceOverrides(child, mergeFlags, rawModes);
            }
        }

        private static int CountDescendants(VFSTreeNode node)
        {
            int count = node.Children.Count;
            for (int i = 0; i < node.Children.Count; i++)
                count += CountDescendants(node.Children[i]);
            return count;
        }

        /// <summary>
        /// 快速判断一批发生变动的 Unity 资产路径是否与当前已加载的 VFS 虚拟磁盘树有关（命中已追踪路径/GUID 或任意 ReferenceFolder 前缀/祖先目录）。
        /// 供 VFSAssetSyncPostprocessor 过滤大工程中的无关资源变更，避免全量重扫。
        /// </summary>
        public static bool IsAnyAssetPathRelevant(IReadOnlyCollection<string> changedAssetPaths)
        {
            if (cachedRoot == null || changedAssetPaths == null || changedAssetPaths.Count == 0)
                return false;

            foreach (string rawPath in changedAssetPaths)
            {
                if (string.IsNullOrEmpty(rawPath))
                    continue;

                string normalized = VFSUtility.NormalizeUnityPath(rawPath).TrimEnd('/');
                if (string.IsNullOrEmpty(normalized))
                    continue;

                if (TrackedUnityPaths.Contains(normalized))
                    return true;

                string guid = AssetDatabase.AssetPathToGUID(normalized);
                if (!string.IsNullOrEmpty(guid) &&
                    (NodesByGuid.ContainsKey(guid) || TrackedFolderGuids.Contains(guid)))
                {
                    return true;
                }

                string asDirPrefix = normalized + "/";
                for (int i = 0; i < ReferenceFolderPrefixes.Count; i++)
                {
                    string refPrefix = ReferenceFolderPrefixes[i];
                    // 变更发生在 ReferenceFolder 内部，或变更路径本身就是某 ReferenceFolder 的祖先目录（如父目录改名/移动/删除）
                    if (normalized.StartsWith(refPrefix, StringComparison.OrdinalIgnoreCase) ||
                        refPrefix.StartsWith(asDirPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void RebuildGuidIndex(VFSTreeNode root)
        {
            NodesByGuid.Clear();
            TrackedUnityPaths.Clear();
            TrackedFolderGuids.Clear();
            ReferenceFolderPrefixes.Clear();
            if (root != null)
                IndexNodeRecursive(root);
        }

        private static void IndexNodeRecursive(VFSTreeNode node)
        {
            if (node.NodeType == VFSNodeType.ReferenceFolder)
            {
                if (!string.IsNullOrEmpty(node.Guid))
                    TrackedFolderGuids.Add(node.Guid);
                if (!string.IsNullOrEmpty(node.UnityAssetPath))
                {
                    string normalizedFolder = VFSUtility.NormalizeUnityPath(node.UnityAssetPath).TrimEnd('/');
                    TrackedUnityPaths.Add(normalizedFolder);
                    ReferenceFolderPrefixes.Add(normalizedFolder + "/");
                }
            }
            else if (node.IsLeafAsset)
            {
                if (!string.IsNullOrEmpty(node.Guid))
                {
                    if (!NodesByGuid.TryGetValue(node.Guid, out List<VFSTreeNode> list))
                    {
                        list = new List<VFSTreeNode>();
                        NodesByGuid.Add(node.Guid, list);
                    }
                    list.Add(node);
                }

                if (!string.IsNullOrEmpty(node.UnityAssetPath))
                    TrackedUnityPaths.Add(VFSUtility.NormalizeUnityPath(node.UnityAssetPath).TrimEnd('/'));
            }

            for (int i = 0; i < node.Children.Count; i++)
                IndexNodeRecursive(node.Children[i]);
        }

        private static VFSTreeNode LoadDiskXml(string fullPath)
        {
            string xml = File.ReadAllText(fullPath, Encoding.UTF8);
            return DeserializeDiskFromFlatXml(xml, Path.GetFileNameWithoutExtension(fullPath));
        }

        public static VFSTreeNode DeserializeDiskFromFlatXml(string xmlText, string fallbackDiskName = "UnnamedDisk")
        {
            if (string.IsNullOrWhiteSpace(xmlText))
                return null;

            var doc = new XmlDocument();
            doc.LoadXml(xmlText);

            XmlNode diskEl = doc.SelectSingleNode("/VFSDisk");
            if (diskEl == null)
                return null;

            XmlNode elementsNode = diskEl.SelectSingleNode("Elements");
            if (elementsNode == null)
                return null;

            VFSTreeNode diskNode = null;
            var stack = new Stack<(int depth, VFSTreeNode node)>();

            foreach (XmlNode itemXml in elementsNode.ChildNodes)
            {
                if (itemXml.NodeType != XmlNodeType.Element || itemXml.Name != "Item")
                    continue;

                if (!int.TryParse(itemXml.Attributes?["Depth"]?.Value, out int depth) || depth < 0)
                    continue;

                string typeText = itemXml.Attributes?["Type"]?.Value;
                if (!Enum.TryParse(typeText, out VFSNodeType nodeType))
                    continue;

                string name = itemXml.Attributes?["Name"]?.Value ?? string.Empty;
                var node = new VFSTreeNode(AllocateId(), nodeType, name)
                {
                    Guid = itemXml.Attributes?["Guid"]?.Value ?? string.Empty,
                    MergeFolderIntoBundle = ParseBoolAttr(itemXml, "MergeBundle"),
                    RawMode = ParseRawModeAttr(itemXml),
                    IsFromReferenceFolder = nodeType == VFSNodeType.ReferenceSubFolder
                };

                if (depth == 0)
                {
                    if (string.IsNullOrWhiteSpace(node.Name))
                        node.Name = diskEl.Attributes?["Name"]?.Value ?? fallbackDiskName;
                    node.NodeType = VFSNodeType.Disk;
                    diskNode = node;
                    stack.Clear();
                    stack.Push((0, diskNode));
                    continue;
                }

                while (stack.Count > 0 && stack.Peek().depth >= depth)
                    stack.Pop();

                if (stack.Count == 0)
                    continue;

                VFSTreeNode parentNode = stack.Peek().node;
                if (parentNode.NodeType == VFSNodeType.ReferenceFolder || parentNode.IsFromReferenceFolder)
                    node.IsFromReferenceFolder = true;

                parentNode.AddChild(node);
                stack.Push((depth, node));
            }

            return diskNode;
        }

        private static bool SaveDiskXmlIfChanged(VFSTreeNode diskNode, string fullPath)
        {
            string xml = SerializeDiskToFlatXml(diskNode);
            if (File.Exists(fullPath))
            {
                string existing = File.ReadAllText(fullPath, Encoding.UTF8);
                if (string.Equals(existing, xml, StringComparison.Ordinal))
                    return false;
            }

            File.WriteAllText(fullPath, xml, new UTF8Encoding(false));
            return true;
        }

        public static string SerializeDiskToFlatXml(VFSTreeNode diskNode)
        {
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                NewLineChars = "\n"
            };

            var sb = new StringBuilder();
            using (var sw = new Utf8StringWriter(sb))
            using (var writer = XmlWriter.Create(sw, settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("VFSDisk");
                writer.WriteAttributeString("Name", diskNode.Name);
                writer.WriteStartElement("Elements");

                WriteFlatNodeXml(writer, diskNode, depth: 0);

                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        private static void WriteFlatNodeXml(XmlWriter writer, VFSTreeNode node, int depth)
        {
            writer.WriteStartElement("Item");
            writer.WriteAttributeString("Depth", depth.ToString());
            writer.WriteAttributeString("Type", node.NodeType.ToString());

            // 仅纯虚拟节点（Disk / VirtualFolder）保存 Name；
            // 所有绑定物理资产/引用目录的节点仅保存 Guid，名称、路径与类型全部实时由 AssetDatabase 反查。
            if (node.NodeType == VFSNodeType.Disk || node.NodeType == VFSNodeType.VirtualFolder)
            {
                writer.WriteAttributeString("Name", node.Name);
            }
            else if (!string.IsNullOrEmpty(node.Guid))
            {
                writer.WriteAttributeString("Guid", node.Guid);
            }

            if (node.MergeFolderIntoBundle)
                writer.WriteAttributeString("MergeBundle", "true");
            if (node.NodeType == VFSNodeType.Asset && node.RawMode != VFSRawMode.Asset)
                writer.WriteAttributeString("RawMode", node.RawMode.ToString());
            writer.WriteEndElement();

            // ReferenceFolder 下的普通子文件由 AssetDatabase 自动重扫，不写满 XML；
            // 仅稀疏持久化用户手动勾选了 MergeBundle 的引用子文件夹，以及手动设置了非默认 RawMode 的引用子文件 Guid。
            if (node.NodeType == VFSNodeType.ReferenceFolder)
            {
                WriteReferenceFolderOverrides(writer, node, depth + 1);
                return;
            }

            for (int i = 0; i < node.Children.Count; i++)
                WriteFlatNodeXml(writer, node.Children[i], depth + 1);
        }

        private static void WriteReferenceFolderOverrides(XmlWriter writer, VFSTreeNode refFolder, int depth)
        {
            for (int i = 0; i < refFolder.Children.Count; i++)
            {
                VFSTreeNode child = refFolder.Children[i];
                if (child.NodeType == VFSNodeType.ReferenceSubFolder)
                {
                    if (child.MergeFolderIntoBundle && !string.IsNullOrEmpty(child.Guid))
                    {
                        writer.WriteStartElement("Item");
                        writer.WriteAttributeString("Depth", depth.ToString());
                        writer.WriteAttributeString("Type", child.NodeType.ToString());
                        writer.WriteAttributeString("Guid", child.Guid);
                        writer.WriteAttributeString("MergeBundle", "true");
                        writer.WriteEndElement();
                    }
                    WriteReferenceFolderOverrides(writer, child, depth + 1);
                }
                else if (child.NodeType == VFSNodeType.Asset &&
                         child.RawMode != VFSRawMode.Asset &&
                         !string.IsNullOrEmpty(child.Guid))
                {
                    writer.WriteStartElement("Item");
                    writer.WriteAttributeString("Depth", depth.ToString());
                    writer.WriteAttributeString("Type", VFSNodeType.Asset.ToString());
                    writer.WriteAttributeString("Guid", child.Guid);
                    writer.WriteAttributeString("RawMode", child.RawMode.ToString());
                    writer.WriteEndElement();
                }
            }
        }

        private static VFSRawMode ParseRawModeAttr(XmlNode node)
        {
            string val = node.Attributes?["RawMode"]?.Value;
            if (!string.IsNullOrEmpty(val) && Enum.TryParse(val, ignoreCase: true, out VFSRawMode mode))
                return mode;
            return VFSRawMode.Asset;
        }

        private static string FormatMissingDisplayName(string guid)
        {
            if (string.IsNullOrEmpty(guid))
                return "Missing";
            string shortGuid = guid.Length > 8 ? guid.Substring(0, 8) : guid;
            return $"Missing ({shortGuid}...)";
        }

        private static bool ParseBoolAttr(XmlNode node, string attrName)
        {
            string val = node.Attributes?[attrName]?.Value;
            return string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static string ToUnityAssetPath(string fullPath)
        {
            string root = VFSUtility.NormalizeUnityPath(VFSEditorPaths.ProjectRootPath).TrimEnd('/') + "/";
            string normalized = VFSUtility.NormalizeUnityPath(fullPath);
            if (normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return normalized.Substring(root.Length);
            return normalized;
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "UnnamedDisk";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Trim());
            for (int i = 0; i < invalid.Length; i++)
                sb.Replace(invalid[i], '_');
            return sb.ToString();
        }
    }
}
