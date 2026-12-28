using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Nova.VFS.Editor
{
    internal readonly struct VFSSubAssetMeta
    {
        public string Name { get; }
        public string TypeName { get; }
        public Type AssetType { get; }
        public int DuplicateOrdinal { get; }
        public int InstanceId { get; }

        public VFSSubAssetMeta(string name, string typeName, Type assetType, int duplicateOrdinal, int instanceId)
        {
            Name = name ?? string.Empty;
            TypeName = typeName ?? string.Empty;
            AssetType = assetType;
            DuplicateOrdinal = duplicateOrdinal;
            InstanceId = instanceId;
        }
    }

    internal sealed class VFSTreeViewItem : TreeViewItem
    {
        public VFSTreeNode Node { get; }

        public VFSTreeViewItem(VFSTreeNode node, int depth)
            : base(node.Id, depth, node.Name)
        {
            Node = node;
        }
    }

    internal sealed class VFSSubAssetTreeViewItem : TreeViewItem
    {
        public VFSTreeNode ParentNode { get; }
        public VFSSubAssetMeta Meta { get; }

        public VFSSubAssetTreeViewItem(int negativeId, int depth, VFSTreeNode parentNode, VFSSubAssetMeta meta)
            : base(negativeId, depth, meta.Name)
        {
            ParentNode = parentNode;
            Meta = meta;
        }
    }

    /// <summary>
    /// VFSBrowser 的资源树视图（对标 Windows 资源管理器与 Unity Project 窗口交互习惯）：
    /// - F2 重命名、Delete 删除、Ctrl+C 复制、Ctrl+X 剪切（半透明灰显）、Ctrl+V 粘贴、Ctrl+D 创建副本、Ctrl+Shift+N 新建虚拟文件夹、Esc 取消剪切；
    /// - 完整右键菜单（新建、复制/剪切/粘贴/副本、复制路径、定位资产、整目录合包、重命名、删除）；
    /// - 支持从 Project 拖入文件/引用文件夹、树内拖拽调整结构、双击展开文件夹或定位资产。
    /// </summary>
    internal sealed class VFSTreeView : TreeView
    {
        private const float IconWidth = 16f;
        private const float IconRightPadding = 4f;
        private const float IconTotalOffset = IconWidth + IconRightPadding;
        private static readonly Color ReferenceFolderTint = new Color(0.42f, 0.78f, 1f, 1f);
        private static readonly Color HoverRowDarkOverlay = new Color(1f, 1f, 1f, 0.065f);
        private static readonly Color HoverRowLightOverlay = new Color(0f, 0f, 0f, 0.065f);
        private static readonly Color DiskRowDarkBg = new Color(0.145f, 0.145f, 0.145f, 1f);
        private static readonly Color DiskRowDarkBorder = new Color(0.09f, 0.09f, 0.09f, 1f);
        private static readonly Color DiskRowLightBg = new Color(0.71f, 0.71f, 0.71f, 1f);
        private static readonly Color DiskRowLightBorder = new Color(0.58f, 0.58f, 0.58f, 1f);
        private static readonly Color PingFallbackFill = new Color(0.96f, 0.78f, 0.18f, 0.88f);
        private static readonly Color PingFallbackBorder = new Color(1f, 0.86f, 0.34f, 1f);

        private static GUIStyle emptyHintStyle;
        private static GUIStyle pingStyle;
        private static bool pingStyleChecked;

        private const double PingHoldDuration = 0.85;
        private const double PingFadeDuration = 0.75;
        private const double PingTotalDuration = PingHoldDuration + PingFadeDuration;
        private const double PingCycleWindow = 4.0;

        private const string InternalDragKey = "VFS_INTERNAL_DRAG_NODE_IDS";

        private static readonly HashSet<string> SkipSubAssetScanExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".prefab", ".unity", ".mat", ".shader", ".shadergraph", ".shadersubgraph", ".compute", ".shadervariants",
            ".cginc", ".hlsl", ".glslinc", ".cs", ".asmdef", ".asmref", ".anim",
            ".wav", ".mp3", ".ogg", ".aiff", ".aif", ".flac", ".mp4", ".mov", ".webm",
            ".txt", ".json", ".xml", ".bytes", ".csv", ".yaml", ".yml", ".md",
            ".rendertexture", ".cubemap", ".physicmaterial", ".physicsmaterial2d",
            ".mixer", ".lighting", ".playable", ".signal", ".preset", ".guiskin",
            ".flare", ".terrainlayer", ".brush", ".mask"
        };

        private static readonly HashSet<string> TextureExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".tif", ".tiff", ".gif", ".exr", ".hdr"
        };

        private static readonly Dictionary<string, VFSSubAssetMeta[]> SubAssetCacheByPath =
            new Dictionary<string, VFSSubAssetMeta[]>(StringComparer.OrdinalIgnoreCase);

        private VFSTreeNode modelRoot;
        private readonly Action onTreeModified;
        private readonly Action onSelectionChanged;
        private readonly Action onRequestRepaint;
        private readonly HashSet<int> usedSubAssetIds = new HashSet<int>();

        // Ping 定位高亮状态（类似 Unity Project / Hierarchy 的黄色胶囊闪烁淡出）
        private readonly HashSet<int> pingItemIds = new HashSet<int>();
        private double pingStartTime = -1d;
        private bool pingUpdateSubscribed;
        private string lastPingKey = string.Empty;
        private int lastPingCycleIndex;

        // 内部剪贴板（支持跨多选与整棵子树复制/剪切/粘贴）
        private readonly List<VFSTreeNode> clipboardNodes = new List<VFSTreeNode>();
        private readonly HashSet<int> cutHighlightIds = new HashSet<int>();
        private bool clipboardIsCut;

        // 预创建模式状态（重命名确认后才正式创建并落盘；取消则撤销）
        private VFSTreeNode pendingCreateNode;
        private VFSTreeNode pendingCreateParent;
        private string pendingDefaultBaseName;

        // 鼠标悬停高亮状态（仿 Hierarchy）
        private bool isMouseOverTree;

        public VFSTreeNode ModelRoot => modelRoot;
        public bool HasClipboardData => clipboardNodes.Count > 0;

        public static void ClearSubAssetCache()
        {
            SubAssetCacheByPath.Clear();
        }

        public static void InvalidateSubAssetCache(params string[][] pathBatches)
        {
            if (pathBatches == null || SubAssetCacheByPath.Count == 0)
                return;

            for (int b = 0; b < pathBatches.Length; b++)
            {
                string[] paths = pathBatches[b];
                if (paths == null)
                    continue;

                for (int i = 0; i < paths.Length; i++)
                {
                    string normalized = VFSUtility.NormalizeUnityPath(paths[i]);
                    if (!string.IsNullOrEmpty(normalized))
                        SubAssetCacheByPath.Remove(normalized);
                }
            }
        }

        public VFSTreeView(
            TreeViewState state,
            VFSTreeNode root,
            Action onTreeModified,
            Action onSelectionChanged = null,
            Action onRequestRepaint = null)
            : base(state)
        {
            modelRoot = root;
            this.onTreeModified = onTreeModified;
            this.onSelectionChanged = onSelectionChanged;
            this.onRequestRepaint = onRequestRepaint;
            showAlternatingRowBackgrounds = false;
            showBorder = true;
            Reload();
        }

        public VFSTreeNode GetPrimarySelectedNode()
        {
            IList<int> selected = GetSelection();
            if (selected == null || selected.Count == 0)
                return null;

            return FindItem(selected[0], rootItem) is VFSTreeViewItem vfsItem ? vfsItem.Node : null;
        }

        public bool TryGetPrimarySelectedPreview(out string displayPath, out string unityAssetPath, out Texture icon)
        {
            displayPath = string.Empty;
            unityAssetPath = string.Empty;
            icon = null;

            IList<int> selected = GetSelection();
            if (selected == null || selected.Count == 0)
                return false;

            TreeViewItem item = FindItem(selected[0], rootItem);
            if (item is VFSSubAssetTreeViewItem subItem)
            {
                string parentPath = subItem.ParentNode?.UnityAssetPath;
                if (string.IsNullOrEmpty(parentPath))
                    return false;

                unityAssetPath = parentPath;
                displayPath = string.IsNullOrEmpty(subItem.Meta.TypeName)
                    ? $"{parentPath} [{subItem.Meta.Name}]"
                    : $"{parentPath} [{subItem.Meta.Name}] ({subItem.Meta.TypeName})";
                icon = GetIconForSubAsset(subItem);
                return true;
            }

            if (item is VFSTreeViewItem vfsItem && !string.IsNullOrEmpty(vfsItem.Node.UnityAssetPath))
            {
                unityAssetPath = vfsItem.Node.UnityAssetPath;
                displayPath = vfsItem.Node.UnityAssetPath;
                icon = AssetDatabase.GetCachedIcon(displayPath);
                return true;
            }

            return false;
        }

        public bool PingFirstConflictNode()
        {
            VFSTreeNode target = FindFirstConflictRecursive(modelRoot);
            if (target == null)
                return false;

            if (!string.IsNullOrEmpty(searchString))
                searchString = string.Empty;

            VFSTreeNode ancestor = target.Parent;
            while (ancestor != null && ancestor.NodeType != VFSNodeType.Root)
            {
                SetExpanded(ancestor.Id, true);
                ancestor = ancestor.Parent;
            }

            SetSelection(
                new[] { target.Id },
                TreeViewSelectionOptions.RevealAndFrame | TreeViewSelectionOptions.FireSelectionChanged);
            SetFocus();
            Repaint();
            return true;
        }

        public bool PingByGuid(string guid, string subAssetName, VFSReferenceFilterKind filterKind)
        {
            if (modelRoot == null || string.IsNullOrWhiteSpace(guid))
                return false;

            string trimmedGuid = guid.Trim();
            string trimmedSub = subAssetName?.Trim() ?? string.Empty;

            var allMatches = new List<VFSTreeNode>();
            CollectMatchingLeafNodes(modelRoot, trimmedGuid, allMatches);
            if (allMatches.Count == 0)
                return false;

            List<VFSTreeNode> preferred = FilterNodesByKind(allMatches, filterKind);
            List<VFSTreeNode> matches = preferred.Count > 0 ? preferred : allMatches;

            if (!string.IsNullOrEmpty(searchString))
                searchString = string.Empty;

            var targetIds = new List<int>(matches.Count);
            for (int i = 0; i < matches.Count; i++)
            {
                VFSTreeNode node = matches[i];
                ExpandAncestors(node);

                int targetId = node.Id;
                if (!string.IsNullOrEmpty(trimmedSub))
                {
                    if (TryFindSubAssetItemId(node.Id, trimmedSub, out int subItemId))
                    {
                        SetExpanded(node.Id, true);
                        targetId = subItemId;
                    }
                }

                if (!targetIds.Contains(targetId))
                    targetIds.Add(targetId);
            }

            if (targetIds.Count == 0)
                return false;

            double now = EditorApplication.timeSinceStartup;
            string pingKey = $"{(int)filterKind}|{trimmedGuid.ToLowerInvariant()}|{trimmedSub}";
            if (string.Equals(lastPingKey, pingKey, StringComparison.Ordinal) &&
                pingStartTime >= 0d &&
                (now - pingStartTime) <= PingCycleWindow &&
                targetIds.Count > 1)
            {
                lastPingCycleIndex = (lastPingCycleIndex + 1) % targetIds.Count;
            }
            else
            {
                lastPingKey = pingKey;
                lastPingCycleIndex = 0;
            }

            pingItemIds.Clear();
            for (int i = 0; i < targetIds.Count; i++)
                pingItemIds.Add(targetIds[i]);

            pingStartTime = now;
            FrameItem(targetIds[lastPingCycleIndex]);
            StartPingAnimation();
            RequestBrowserRepaint();
            return true;
        }

        public void StopPingAnimation()
        {
            if (pingUpdateSubscribed)
            {
                EditorApplication.update -= UpdatePingAnimation;
                pingUpdateSubscribed = false;
            }

            pingItemIds.Clear();
            pingStartTime = -1d;
        }

        private void StartPingAnimation()
        {
            if (pingUpdateSubscribed)
                return;

            pingUpdateSubscribed = true;
            EditorApplication.update += UpdatePingAnimation;
        }

        private void UpdatePingAnimation()
        {
            if (pingItemIds.Count == 0 || pingStartTime < 0d)
            {
                StopPingAnimation();
                return;
            }

            double elapsed = EditorApplication.timeSinceStartup - pingStartTime;
            if (elapsed >= PingTotalDuration)
            {
                StopPingAnimation();
                RequestBrowserRepaint();
                return;
            }

            RequestBrowserRepaint();
        }

        private void RequestBrowserRepaint()
        {
            if (onRequestRepaint != null)
                onRequestRepaint();
            else
                Repaint();
        }

        private float GetPingAlpha(int itemId)
        {
            if (pingStartTime < 0d || pingItemIds.Count == 0 || !pingItemIds.Contains(itemId))
                return 0f;

            double elapsed = EditorApplication.timeSinceStartup - pingStartTime;
            if (elapsed < 0d)
                return 1f;
            if (elapsed <= PingHoldDuration)
                return 1f;
            if (elapsed >= PingTotalDuration)
                return 0f;

            return 1f - (float)((elapsed - PingHoldDuration) / PingFadeDuration);
        }

        private void ExpandAncestors(VFSTreeNode node)
        {
            VFSTreeNode ancestor = node?.Parent;
            while (ancestor != null && ancestor.NodeType != VFSNodeType.Root)
            {
                SetExpanded(ancestor.Id, true);
                ancestor = ancestor.Parent;
            }
        }

        private bool TryFindSubAssetItemId(int parentNodeId, string subAssetName, out int subItemId)
        {
            subItemId = 0;
            TreeViewItem parentItem = FindItem(parentNodeId, rootItem);
            if (parentItem == null || !parentItem.hasChildren)
                return false;

            int caseInsensitiveFallback = 0;
            for (int i = 0; i < parentItem.children.Count; i++)
            {
                if (!(parentItem.children[i] is VFSSubAssetTreeViewItem subItem))
                    continue;

                if (string.Equals(subItem.Meta.Name, subAssetName, StringComparison.Ordinal))
                {
                    subItemId = subItem.id;
                    return true;
                }

                if (caseInsensitiveFallback == 0 &&
                    string.Equals(subItem.Meta.Name, subAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    caseInsensitiveFallback = subItem.id;
                }
            }

            if (caseInsensitiveFallback != 0)
            {
                subItemId = caseInsensitiveFallback;
                return true;
            }

            return false;
        }

        private static void CollectMatchingLeafNodes(VFSTreeNode node, string guid, List<VFSTreeNode> output)
        {
            if (node == null)
                return;

            if (node.IsLeafAsset &&
                !node.IsMissingAsset &&
                string.Equals(node.Guid, guid, StringComparison.OrdinalIgnoreCase))
            {
                output.Add(node);
            }

            for (int i = 0; i < node.Children.Count; i++)
                CollectMatchingLeafNodes(node.Children[i], guid, output);
        }

        private static List<VFSTreeNode> FilterNodesByKind(List<VFSTreeNode> nodes, VFSReferenceFilterKind filterKind)
        {
            var result = new List<VFSTreeNode>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                VFSTreeNode n = nodes[i];
                bool ok;
                switch (filterKind)
                {
                    case VFSReferenceFilterKind.RawFile:
                        ok = n.ExportsRawFile;
                        break;
                    case VFSReferenceFilterKind.Scene:
                        ok = n.NodeType == VFSNodeType.Scene;
                        break;
                    case VFSReferenceFilterKind.Asset:
                        ok = n.ExportsUnityAsset;
                        break;
                    default:
                        ok = true;
                        break;
                }
                if (ok)
                    result.Add(n);
            }
            return result;
        }

        private static void DrawPingHighlight(Rect fullRowRect, float contentStartX, float contentWidth, float pingAlpha)
        {
            if (Event.current.type != EventType.Repaint || pingAlpha <= 0f)
                return;

            float pillX = Mathf.Max(fullRowRect.x + 1f, contentStartX - 4f);
            float maxWidth = Mathf.Max(20f, fullRowRect.xMax - pillX - 2f);
            float pillWidth = Mathf.Min(maxWidth, contentWidth + 10f);
            var pillRect = new Rect(pillX, fullRowRect.y, pillWidth, fullRowRect.height);

            if (!pingStyleChecked)
            {
                pingStyleChecked = true;
                pingStyle = GUI.skin != null ? GUI.skin.FindStyle("PR Ping") : null;
            }

            Color prevColor = GUI.color;
            if (pingStyle != null)
            {
                GUI.color = new Color(1f, 1f, 1f, pingAlpha);
                pingStyle.Draw(pillRect, false, false, false, false);
            }
            else
            {
                Color fill = new Color(PingFallbackFill.r, PingFallbackFill.g, PingFallbackFill.b, PingFallbackFill.a * pingAlpha);
                Color border = new Color(PingFallbackBorder.r, PingFallbackBorder.g, PingFallbackBorder.b, PingFallbackBorder.a * pingAlpha);
                EditorGUI.DrawRect(pillRect, fill);
                EditorGUI.DrawRect(new Rect(pillRect.x, pillRect.y, pillRect.width, 1f), border);
                EditorGUI.DrawRect(new Rect(pillRect.x, pillRect.yMax - 1f, pillRect.width, 1f), border);
                EditorGUI.DrawRect(new Rect(pillRect.x, pillRect.y, 1f, pillRect.height), border);
                EditorGUI.DrawRect(new Rect(pillRect.xMax - 1f, pillRect.y, 1f, pillRect.height), border);
            }
            GUI.color = prevColor;
        }

        private static VFSTreeNode FindFirstConflictRecursive(VFSTreeNode node)
        {
            if (node == null)
                return null;
            if (node.HasNameConflict)
                return node;

            for (int i = 0; i < node.Children.Count; i++)
            {
                VFSTreeNode found = FindFirstConflictRecursive(node.Children[i]);
                if (found != null)
                    return found;
            }
            return null;
        }

        protected override void SelectionChanged(IList<int> selectedIds)
        {
            base.SelectionChanged(selectedIds);
            onSelectionChanged?.Invoke();
        }

        public void SetRoot(VFSTreeNode root)
        {
            CancelPendingCreate(reload: false);
            StopPingAnimation();
            modelRoot = root;
            ClearCutHighlight();
            Reload();
        }

        protected override TreeViewItem BuildRoot()
        {
            usedSubAssetIds.Clear();
            var rootItem = new TreeViewItem(0, -1, "Root");
            if (modelRoot != null)
            {
                modelRoot.SortChildrenRecursive();
                for (int i = 0; i < modelRoot.Children.Count; i++)
                    BuildSubtree(modelRoot.Children[i], 0, rootItem);
            }

            if (!rootItem.hasChildren)
                rootItem.children = new List<TreeViewItem>();

            return rootItem;
        }

        private void BuildSubtree(VFSTreeNode node, int depth, TreeViewItem parentItem)
        {
            var item = new VFSTreeViewItem(node, depth);
            parentItem.AddChild(item);

            for (int i = 0; i < node.Children.Count; i++)
                BuildSubtree(node.Children[i], depth + 1, item);

            if (node.ExportsUnityAsset && !node.IsMissingAsset && !string.IsNullOrEmpty(node.UnityAssetPath))
            {
                VFSSubAssetMeta[] subAssets = GetOrLoadSubAssets(node.UnityAssetPath);
                for (int i = 0; i < subAssets.Length; i++)
                {
                    int subId = AllocateStableSubAssetId(node.Id, subAssets[i]);
                    item.AddChild(new VFSSubAssetTreeViewItem(subId, depth + 1, node, subAssets[i]));
                }
            }
        }

        protected override void RowGUI(RowGUIArgs args)
        {
            if (args.item is VFSSubAssetTreeViewItem subItem)
            {
                DrawSubAssetRowGUI(args, subItem);
                return;
            }

            if (args.item is not VFSTreeViewItem vfsItem)
            {
                base.RowGUI(args);
                return;
            }

            VFSTreeNode node = vfsItem.Node;
            Rect fullRowRect = args.rowRect;

            // 虚拟磁盘行绘制类似 Unity Hierarchy 场景根的深色背景条
            if (node.NodeType == VFSNodeType.Disk && !args.selected)
            {
                Color bg = EditorGUIUtility.isProSkin ? DiskRowDarkBg : DiskRowLightBg;
                Color border = EditorGUIUtility.isProSkin ? DiskRowDarkBorder : DiskRowLightBorder;
                EditorGUI.DrawRect(fullRowRect, bg);
                //EditorGUI.DrawRect(new Rect(fullRowRect.x, fullRowRect.y, fullRowRect.width, 1f), border);
                EditorGUI.DrawRect(new Rect(fullRowRect.x, fullRowRect.yMax - 1, fullRowRect.width, 1f), border);
            }

            // 鼠标悬停行高亮（类似 Hierarchy，选中或重命名时不叠加）
            if (Event.current.type == EventType.Repaint &&
                isMouseOverTree &&
                !args.selected &&
                !args.isRenaming &&
                fullRowRect.Contains(Event.current.mousePosition))
            {
                EditorGUI.DrawRect(fullRowRect, EditorGUIUtility.isProSkin ? HoverRowDarkOverlay : HoverRowLightOverlay);
            }

            Rect rect = fullRowRect;
            float indent = GetContentIndent(args.item);
            rect.x += indent;
            rect.width -= indent;

            Color prevColor = GUI.color;
            bool isCut = clipboardIsCut && cutHighlightIds.Contains(node.Id);
            float alpha = isCut ? 0.45f : 1f;

            string suffix = BuildStatusSuffix(node);
            string displayLabel = string.IsNullOrEmpty(suffix) ? node.Name : $"{node.Name}   {suffix}";
            GUIStyle labelStyle = node.NodeType == VFSNodeType.Disk ? EditorStyles.boldLabel : EditorStyles.label;
            Texture icon = GetIconForNode(node);

            float pingAlpha = args.isRenaming ? 0f : GetPingAlpha(args.item.id);
            if (pingAlpha > 0f)
            {
                float textWidth = labelStyle.CalcSize(new GUIContent(displayLabel)).x;
                float iconOffset = icon != null ? IconTotalOffset : 0f;
                DrawPingHighlight(fullRowRect, rect.x, iconOffset + textWidth, pingAlpha);
            }

            // 绘制类型图标（引用文件夹使用独立蓝色着色区分）
            if (icon != null)
            {
                var iconRect = new Rect(rect.x, rect.y, IconWidth, IconWidth);
                bool isRefFolder = node.NodeType == VFSNodeType.ReferenceFolder || node.NodeType == VFSNodeType.ReferenceSubFolder;
                GUI.color = isRefFolder
                    ? new Color(ReferenceFolderTint.r, ReferenceFolderTint.g, ReferenceFolderTint.b, alpha)
                    : new Color(prevColor.r, prevColor.g, prevColor.b, alpha);
                GUI.DrawTexture(iconRect, icon, ScaleMode.ScaleToFit);
                rect.x += IconTotalOffset;
                rect.width -= IconTotalOffset;
            }

            // 重命名中输入框由 Unity 绘制，跳过原文本绘制避免重影
            if (!args.isRenaming)
            {
                if (node.HasNameConflict || node.IsMissingAsset)
                    GUI.color = new Color(1f, 0.35f, 0.35f, isCut ? 0.55f : 1f);
                else
                    GUI.color = new Color(prevColor.r, prevColor.g, prevColor.b, alpha);

                var labelRect = new Rect(rect.x, rect.y - 1, rect.width, rect.height);
                GUI.Label(labelRect, displayLabel, labelStyle);
            }

            GUI.color = prevColor;
        }

        protected override Rect GetRenameRect(Rect rowRect, int row, TreeViewItem item)
        {
            Rect rect = base.GetRenameRect(rowRect, row, item);
            rect.x += IconTotalOffset;
            rect.width = Mathf.Max(40f, rect.width - IconTotalOffset);
            return rect;
        }

        private static string BuildStatusSuffix(VFSTreeNode node)
        {
            var tags = new List<string>();
            if (node.IsAutoRaw || (node.NodeType == VFSNodeType.Asset && node.RawMode == VFSRawMode.RawOnly))
                tags.Add("[Raw]");
            else if (node.NodeType == VFSNodeType.Asset && node.RawMode == VFSRawMode.AssetAndRaw)
                tags.Add("[Asset+Raw]");

            if (node.MergeFolderIntoBundle)
                tags.Add("[合并打包]");
            if (node.HasNameConflict)
                tags.Add("[重名冲突!]");
            if (node.IsMissingAsset)
                tags.Add("[资产丢失!]");

            return tags.Count > 0 ? string.Join(" ", tags) : string.Empty;
        }

        private Texture GetIconForNode(VFSTreeNode node)
        {
            switch (node.NodeType)
            {
                case VFSNodeType.Disk:
                    return LoadBuiltinIcon("FolderFavorite Icon", "d_FolderFavorite Icon", "Folder Icon");
                case VFSNodeType.VirtualFolder:
                case VFSNodeType.ReferenceFolder:
                case VFSNodeType.ReferenceSubFolder:
                    if (node.Children.Count == 0)
                        return LoadBuiltinIcon("d_FolderEmpty Icon", "FolderEmpty Icon", "Folder Icon");
                    if (IsExpanded(node.Id))
                        return LoadBuiltinIcon("d_FolderOpened Icon", "FolderOpened Icon", "Folder Icon");
                    return LoadBuiltinIcon("d_Folder Icon", "Folder Icon");
                case VFSNodeType.Scene:
                    return LoadBuiltinIcon("SceneAsset Icon", "d_SceneAsset Icon");
                case VFSNodeType.RawFile:
                    return LoadBuiltinIcon("DefaultAsset Icon", "d_DefaultAsset Icon");
                default:
                    if (!string.IsNullOrEmpty(node.UnityAssetPath))
                        return AssetDatabase.GetCachedIcon(node.UnityAssetPath);
                    return LoadBuiltinIcon("Prefab Icon", "d_Prefab Icon");
            }
        }

        private static Texture LoadBuiltinIcon(params string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                Texture tex = EditorGUIUtility.FindTexture(candidates[i]);
                if (tex != null)
                    return tex;

                GUIContent content = EditorGUIUtility.IconContent(candidates[i]);
                if (content != null && content.image != null)
                    return content.image;
            }
            return null;
        }

        public override void OnGUI(Rect rect)
        {
            Event evt = Event.current;
            if (evt.type == EventType.MouseMove)
            {
                bool inside = rect.Contains(evt.mousePosition);
                if (inside || isMouseOverTree)
                {
                    isMouseOverTree = inside;
                    Repaint();
                }
            }
            else if (evt.type == EventType.MouseLeaveWindow && isMouseOverTree)
            {
                isMouseOverTree = false;
                Repaint();
            }

            HandleCommandEvent();
            base.OnGUI(rect);

            if (evt.type == EventType.Repaint && (modelRoot == null || modelRoot.Children.Count == 0))
                DrawEmptyTreeHint(rect);
        }

        private static void DrawEmptyTreeHint(Rect rect)
        {
            if (emptyHintStyle == null)
            {
                emptyHintStyle = new GUIStyle(EditorStyles.centeredGreyMiniLabel)
                {
                    wordWrap = true,
                    fontSize = 11
                };
            }
            Rect hintRect = new Rect(rect.x + 16f, rect.y + Mathf.Max(20f, (rect.height - 36f) * 0.42f), Mathf.Max(40f, rect.width - 32f), 36f);
            GUI.Label(hintRect, "暂无虚拟磁盘\n点击左上角「+」或右键新建虚拟磁盘", emptyHintStyle);
        }

        // =====================================================================
        // 右键菜单与双击
        // =====================================================================

        protected override void ContextClicked()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Create Virtual Disk"), false, CreateNewDisk);

            if (HasClipboardData && CanPasteToRoot())
                menu.AddItem(new GUIContent("Paste Virtual Disk\tCtrl+V"), false, () => PasteClipboardInto(modelRoot));

            menu.ShowAsContext();
            Event.current.Use();
        }

        protected override void ContextClickedItem(int id)
        {
            TreeViewItem clicked = FindItem(id, rootItem);
            if (clicked is VFSSubAssetTreeViewItem subItem)
            {
                ShowSubAssetContextMenu(subItem);
                return;
            }

            if (!(clicked is VFSTreeViewItem vfsItem))
                return;

            VFSTreeNode node = vfsItem.Node;
            bool isReferenceNode =
                node.IsFromReferenceFolder ||
                node.NodeType == VFSNodeType.ReferenceFolder ||
                node.NodeType == VFSNodeType.ReferenceSubFolder;
            VFSTreeNode containerTarget = ResolveManualContainer(node);
            VFSTreeNode createFolderTarget = isReferenceNode ? null : containerTarget;
            List<VFSTreeNode> selectedTopNodes = GetTopLevelSelectedNodes();
            bool canCutSelection = CanCutNodes(selectedTopNodes);
            bool canDeleteSelection = CanDeleteNodes(selectedTopNodes);
            bool canDuplicateSelection = CanDuplicateNodes(selectedTopNodes);
            bool canRevealInExplorer = !string.IsNullOrEmpty(node.UnityAssetPath);

            var menu = new GenericMenu();

            // 1. Create & common editing (invalid items disabled)
            menu.AddItem(new GUIContent("Create/Virtual Disk"), false, CreateNewDisk);

            if (createFolderTarget != null)
                menu.AddItem(new GUIContent("Create/Virtual Folder"), false, () => CreateVirtualFolder(createFolderTarget));
            else
                menu.AddDisabledItem(new GUIContent("Create/Virtual Folder"));

            if (canRevealInExplorer)
                menu.AddItem(new GUIContent("Show in Explorer"), false, () => RevealAssetInExplorer(node.UnityAssetPath));
            else
                menu.AddDisabledItem(new GUIContent("Show in Explorer"));

            if (canCutSelection)
                menu.AddItem(new GUIContent("Cut\tCtrl+X"), false, CutSelectedNodes);
            else
                menu.AddDisabledItem(new GUIContent("Cut\tCtrl+X"));

            menu.AddItem(new GUIContent("Copy\tCtrl+C"), false, CopySelectedNodes);

            if (HasClipboardData && CanPasteInto(containerTarget))
                menu.AddItem(new GUIContent("Paste\tCtrl+V"), false, () => PasteClipboardInto(containerTarget));
            else
                menu.AddDisabledItem(new GUIContent("Paste\tCtrl+V"));

            string deleteLabel = selectedTopNodes.Count > 1
                ? $"Delete ({selectedTopNodes.Count})\tDel"
                : "Delete\tDel";
            if (canDeleteSelection)
                menu.AddItem(new GUIContent(deleteLabel), false, DeleteSelectedNodes);
            else
                menu.AddDisabledItem(new GUIContent(deleteLabel));

            // 2. Rename & duplicate
            menu.AddSeparator("");
            if (CanRename(vfsItem))
                menu.AddItem(new GUIContent("Rename\tF2"), false, () => BeginRename(vfsItem));
            else
                menu.AddDisabledItem(new GUIContent("Rename\tF2"));

            if (canDuplicateSelection)
                menu.AddItem(new GUIContent("Duplicate\tCtrl+D"), false, DuplicateSelectedNodes);
            else
                menu.AddDisabledItem(new GUIContent("Duplicate\tCtrl+D"));

            // 3. Path & bundle option
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("Copy Path"), false, () =>
            {
                string path = node.GetVfsPath();
                EditorGUIUtility.systemCopyBuffer = path;
                Debug.Log($"[VFS] Copied path: {path}");
            });

            if (node.CanToggleFolderMerge)
            {
                menu.AddItem(
                    new GUIContent("Merge Bundle"),
                    node.MergeFolderIntoBundle,
                    () =>
                    {
                        node.MergeFolderIntoBundle = !node.MergeFolderIntoBundle;
                        NotifyChanged();
                    });
            }
            else
            {
                menu.AddDisabledItem(new GUIContent("Merge Bundle"));
            }

            AddRawModeContextMenuItems(menu, node, selectedTopNodes);

            menu.ShowAsContext();
            Event.current.Use();
        }

        private void AddRawModeContextMenuItems(GenericMenu menu, VFSTreeNode primaryNode, List<VFSTreeNode> selectedNodes)
        {
            bool allConfigurable = selectedNodes != null && selectedNodes.Count > 0;
            if (allConfigurable)
            {
                for (int i = 0; i < selectedNodes.Count; i++)
                {
                    if (!selectedNodes[i].CanConfigureRawMode)
                    {
                        allConfigurable = false;
                        break;
                    }
                }
            }

            if (allConfigurable)
            {
                VFSRawMode firstMode = selectedNodes[0].RawMode;
                bool uniform = true;
                for (int i = 1; i < selectedNodes.Count; i++)
                {
                    if (selectedNodes[i].RawMode != firstMode)
                    {
                        uniform = false;
                        break;
                    }
                }

                List<VFSTreeNode> targets = new List<VFSTreeNode>(selectedNodes);
                void ApplyMode(VFSRawMode mode)
                {
                    bool anyChanged = false;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        if (targets[i].RawMode != mode)
                        {
                            targets[i].RawMode = mode;
                            anyChanged = true;
                        }
                    }
                    if (anyChanged)
                        NotifyChanged();
                }

                menu.AddItem(new GUIContent("Raw Mode/Asset (Default)"), uniform && firstMode == VFSRawMode.Asset, () => ApplyMode(VFSRawMode.Asset));
                menu.AddItem(new GUIContent("Raw Mode/Raw Only"), uniform && firstMode == VFSRawMode.RawOnly, () => ApplyMode(VFSRawMode.RawOnly));
                menu.AddItem(new GUIContent("Raw Mode/Asset + Raw"), uniform && firstMode == VFSRawMode.AssetAndRaw, () => ApplyMode(VFSRawMode.AssetAndRaw));
                return;
            }

            bool singleAutoRaw = selectedNodes != null && selectedNodes.Count == 1 && primaryNode.IsAutoRaw;
            menu.AddDisabledItem(new GUIContent("Raw Mode/Asset (Default)"));
            menu.AddDisabledItem(new GUIContent(singleAutoRaw ? "Raw Mode/Raw Only (Auto)" : "Raw Mode/Raw Only"), singleAutoRaw);
            menu.AddDisabledItem(new GUIContent("Raw Mode/Asset + Raw"));
        }

        protected override void DoubleClickedItem(int id)
        {
            TreeViewItem clicked = FindItem(id, rootItem);
            if (clicked is VFSSubAssetTreeViewItem subItem)
            {
                PingSubAsset(subItem);
                return;
            }

            if (!(clicked is VFSTreeViewItem vfsItem))
                return;

            VFSTreeNode node = vfsItem.Node;
            if (node.NodeType == VFSNodeType.ReferenceFolder || node.NodeType == VFSNodeType.ReferenceSubFolder)
            {
                if (!string.IsNullOrEmpty(node.UnityAssetPath))
                    PingUnityAsset(node.UnityAssetPath);
                return;
            }

            if (node.IsFolder)
            {
                SetExpanded(id, !IsExpanded(id));
                return;
            }

            if (!string.IsNullOrEmpty(node.UnityAssetPath))
                PingUnityAsset(node.UnityAssetPath);
        }

        // =====================================================================
        // 键盘快捷键与 Unity 编辑命令（F2 / Delete / Ctrl+C / X / V / D / Esc）
        // =====================================================================

        private void HandleCommandEvent()
        {
            if (!HasFocus() || EditorGUIUtility.editingTextField)
                return;

            Event evt = Event.current;
            if (evt == null)
                return;

            string cmd = evt.commandName;
            bool isValidate = evt.type == EventType.ValidateCommand;
            bool isExecute = evt.type == EventType.ExecuteCommand;
            if (!isValidate && !isExecute)
                return;

            switch (cmd)
            {
                case "Copy":
                    if (GetTopLevelSelectedNodes().Count > 0)
                    {
                        if (isExecute) CopySelectedNodes();
                        evt.Use();
                    }
                    break;
                case "Cut":
                    if (CanCutNodes(GetTopLevelSelectedNodes()))
                    {
                        if (isExecute) CutSelectedNodes();
                        evt.Use();
                    }
                    break;
                case "Paste":
                    if (HasClipboardData)
                    {
                        VFSTreeNode pasteTarget = ResolvePasteTargetForCurrentSelection();
                        if (CanPasteInto(pasteTarget))
                        {
                            if (isExecute) PasteClipboardInto(pasteTarget);
                            evt.Use();
                        }
                    }
                    break;
                case "Duplicate":
                    if (CanDuplicateNodes(GetTopLevelSelectedNodes()))
                    {
                        if (isExecute) DuplicateSelectedNodes();
                        evt.Use();
                    }
                    break;
                case "Delete":
                case "SoftDelete":
                    if (CanDeleteNodes(GetTopLevelSelectedNodes()))
                    {
                        if (isExecute) DeleteSelectedNodes();
                        evt.Use();
                    }
                    break;
            }
        }

        protected override void KeyEvent()
        {
            if (EditorGUIUtility.editingTextField)
                return;

            Event evt = Event.current;
            if (evt == null || evt.type != EventType.KeyDown)
                return;

            bool ctrlOrCmd = evt.control || evt.command;

            if (evt.keyCode == KeyCode.F2 && !ctrlOrCmd && !evt.shift && !evt.alt)
            {
                BeginRenameSelected();
                evt.Use();
                return;
            }

            if (evt.keyCode == KeyCode.Delete && !ctrlOrCmd)
            {
                DeleteSelectedNodes();
                evt.Use();
                return;
            }

            if (evt.keyCode == KeyCode.Escape)
            {
                if (clipboardIsCut)
                {
                    ClearCutHighlight();
                    clipboardNodes.Clear();
                    Repaint();
                    evt.Use();
                }
                return;
            }

            if (ctrlOrCmd && !evt.shift && !evt.alt)
            {
                switch (evt.keyCode)
                {
                    case KeyCode.C:
                        CopySelectedNodes();
                        evt.Use();
                        break;
                    case KeyCode.X:
                        CutSelectedNodes();
                        evt.Use();
                        break;
                    case KeyCode.V:
                        PasteClipboardInto(ResolvePasteTargetForCurrentSelection());
                        evt.Use();
                        break;
                    case KeyCode.D:
                        DuplicateSelectedNodes();
                        evt.Use();
                        break;
                }
            }
        }

        protected override bool CanRename(TreeViewItem item)
        {
            if (!(item is VFSTreeViewItem vfsItem))
                return false;

            VFSTreeNode node = vfsItem.Node;
            return node.NodeType == VFSNodeType.Disk ||
                   node.NodeType == VFSNodeType.VirtualFolder;
        }

        protected override void RenameEnded(RenameEndedArgs args)
        {
            // 预创建节点：取消则直接撤销创建；空名或同级重名自动应用默认唯一命名
            if (pendingCreateNode != null && args.itemID == pendingCreateNode.Id)
            {
                VFSTreeNode created = pendingCreateNode;
                VFSTreeNode parent = pendingCreateParent;
                string defaultBase = pendingDefaultBaseName;
                pendingCreateNode = null;
                pendingCreateParent = null;
                pendingDefaultBaseName = null;

                if (!args.acceptedRename)
                {
                    created.RemoveFromParent();
                    Reload();
                    return;
                }

                string cleaned = SanitizeNodeName(args.newName);
                string targetBase = string.IsNullOrEmpty(cleaned) ? defaultBase : cleaned;
                created.Name = MakeUniqueChildName(parent, targetBase, exclude: created);

                NotifyChanged();
                SetSelection(new[] { created.Id }, TreeViewSelectionOptions.RevealAndFrame);
                return;
            }

            if (!args.acceptedRename)
                return;

            if (FindItem(args.itemID, rootItem) is VFSTreeViewItem vfsItem && CanRename(vfsItem))
            {
                string cleaned = SanitizeNodeName(args.newName);
                if (string.IsNullOrEmpty(cleaned))
                    return;

                VFSTreeNode node = vfsItem.Node;
                node.Name = MakeUniqueChildName(node.Parent, cleaned, exclude: node);
                NotifyChanged();
            }
        }

        // =====================================================================
        // 拖拽处理（支持从 Project 拖入文件/文件夹 + 树内移动）
        // =====================================================================

        protected override bool CanStartDrag(CanStartDragArgs args)
        {
            for (int i = 0; i < args.draggedItemIDs.Count; i++)
            {
                if (!(FindItem(args.draggedItemIDs[i], rootItem) is VFSTreeViewItem vfsItem))
                    return false;

                if (vfsItem.Node.IsFromReferenceFolder || vfsItem.Node.NodeType == VFSNodeType.Disk)
                    return false;
            }
            return args.draggedItemIDs.Count > 0;
        }

        protected override void SetupDragAndDrop(SetupDragAndDropArgs args)
        {
            DragAndDrop.PrepareStartDrag();
            DragAndDrop.SetGenericData(InternalDragKey, new List<int>(args.draggedItemIDs));
            DragAndDrop.StartDrag("Move VFS Nodes");
        }

        protected override DragAndDropVisualMode HandleDragAndDrop(DragAndDropArgs args)
        {
            VFSTreeNode targetParent = ResolveDropTarget(args.parentItem);
            if (targetParent == null || !targetParent.CanAcceptManualChildren)
                return DragAndDropVisualMode.Rejected;

            // 1. 树内拖拽：允许拖到跨目录的文件夹、节点或插入线位置（均落入所属目标虚拟目录并保持字典序，不支持同目录拖拽排序）
            if (DragAndDrop.GetGenericData(InternalDragKey) is List<int> draggedIds && draggedIds.Count > 0)
            {
                bool hasMovableNode = false;
                for (int i = 0; i < draggedIds.Count; i++)
                {
                    if (!(FindItem(draggedIds[i], rootItem) is VFSTreeViewItem draggedItem))
                        continue;

                    VFSTreeNode draggedNode = draggedItem.Node;
                    if (ReferenceEquals(draggedNode, targetParent) ||
                        ReferenceEquals(draggedNode.Parent, targetParent) ||
                        targetParent.IsDescendantOf(draggedNode))
                    {
                        continue;
                    }

                    hasMovableNode = true;
                    break;
                }

                if (!hasMovableNode)
                    return DragAndDropVisualMode.Rejected;

                if (args.performDrop)
                {
                    for (int i = 0; i < draggedIds.Count; i++)
                    {
                        if (!(FindItem(draggedIds[i], rootItem) is VFSTreeViewItem draggedItem))
                            continue;

                        VFSTreeNode draggedNode = draggedItem.Node;
                        if (ReferenceEquals(draggedNode, targetParent) ||
                            ReferenceEquals(draggedNode.Parent, targetParent) ||
                            targetParent.IsDescendantOf(draggedNode))
                        {
                            continue;
                        }

                        if (IsVirtualNamedNode(draggedNode) && HasSiblingWithName(targetParent, draggedNode.Name, exclude: draggedNode))
                            draggedNode.Name = MakeUniqueChildName(targetParent, draggedNode.Name, exclude: draggedNode);

                        targetParent.AddChild(draggedNode);
                    }
                    SetExpanded(targetParent.Id, true);
                    NotifyChanged();
                }
                return DragAndDropVisualMode.Move;
            }

            // 2. 从 Project 窗口拖入外部资产或文件夹
            if (DragAndDrop.paths != null && DragAndDrop.paths.Length > 0)
            {
                if (args.performDrop)
                {
                    for (int i = 0; i < DragAndDrop.paths.Length; i++)
                    {
                        string assetPath = VFSUtility.NormalizeUnityPath(DragAndDrop.paths[i]);
                        if (!assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                            continue;

                        VFSTreeNode created = VFSDiskStore.CreateNodeFromUnityPath(assetPath, isFromReferenceFolder: false);
                        if (created != null)
                            targetParent.AddChild(created);
                    }
                    SetExpanded(targetParent.Id, true);
                    NotifyChanged();
                }
                return DragAndDropVisualMode.Copy;
            }

            return DragAndDropVisualMode.Rejected;
        }

        // =====================================================================
        // 节点增删改与剪贴板操作实现
        // =====================================================================

        public void CreateVirtualFolderForSelection()
        {
            VFSTreeNode target = ResolveManualContainerForCurrentSelection();
            if (target == null && modelRoot != null && modelRoot.Children.Count > 0)
                target = modelRoot.Children[0];

            if (target != null && target.CanAcceptManualChildren)
                CreateVirtualFolder(target);
        }

        public void CreateNewDisk()
        {
            BeginPendingCreate(modelRoot, VFSNodeType.Disk, "NewDisk");
        }

        private void CreateVirtualFolder(VFSTreeNode parent)
        {
            BeginPendingCreate(parent, VFSNodeType.VirtualFolder, "NewFolder");
        }

        private void BeginPendingCreate(VFSTreeNode parent, VFSNodeType nodeType, string defaultBaseName)
        {
            if (parent == null)
                return;

            CancelPendingCreate(reload: false);

            string initialName = MakeUniqueChildName(parent, defaultBaseName);
            var tempNode = new VFSTreeNode(VFSDiskStore.AllocateId(), nodeType, initialName);
            parent.AddChild(tempNode);

            pendingCreateNode = tempNode;
            pendingCreateParent = parent;
            pendingDefaultBaseName = defaultBaseName;

            if (parent != modelRoot)
                SetExpanded(parent.Id, true);

            // 仅局部刷新树视图，不写 XML、不触发 AssetDatabase.Refresh，待重命名确认后才正式保存
            Reload();
            SelectAndBeginRename(tempNode.Id);
        }

        private void CancelPendingCreate(bool reload)
        {
            if (pendingCreateNode == null)
                return;

            pendingCreateNode.RemoveFromParent();
            pendingCreateNode = null;
            pendingCreateParent = null;
            pendingDefaultBaseName = null;
            if (reload)
                Reload();
        }

        private void BeginRenameSelected()
        {
            IList<int> selected = GetSelection();
            if (selected == null || selected.Count == 0)
                return;

            if (FindItem(selected[0], rootItem) is VFSTreeViewItem vfsItem && CanRename(vfsItem))
                BeginRename(vfsItem);
        }

        private void CopySelectedNodes()
        {
            List<VFSTreeNode> nodes = GetTopLevelSelectedNodes();
            if (nodes.Count == 0)
                return;

            ClearCutHighlight();
            clipboardNodes.Clear();
            clipboardNodes.AddRange(nodes);
            clipboardIsCut = false;
            Repaint();
        }

        private void CutSelectedNodes()
        {
            List<VFSTreeNode> nodes = GetTopLevelSelectedNodes();
            if (!CanCutNodes(nodes))
                return;

            ClearCutHighlight();
            clipboardNodes.Clear();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (!nodes[i].IsFromReferenceFolder && nodes[i].NodeType != VFSNodeType.Disk)
                {
                    clipboardNodes.Add(nodes[i]);
                    AddSubtreeIdsToCutHighlight(nodes[i]);
                }
            }

            clipboardIsCut = clipboardNodes.Count > 0;
            Repaint();
        }

        private void PasteClipboardInto(VFSTreeNode targetParent)
        {
            if (!HasClipboardData || targetParent == null || !CanPasteInto(targetParent))
                return;

            var pastedIds = new List<int>();
            bool changed = false;

            if (clipboardIsCut)
            {
                for (int i = 0; i < clipboardNodes.Count; i++)
                {
                    VFSTreeNode src = clipboardNodes[i];
                    if (src.Parent == null)
                        continue;
                    if (ReferenceEquals(src, targetParent) || targetParent.IsDescendantOf(src))
                        continue;

                    if (IsVirtualNamedNode(src) && !ReferenceEquals(src.Parent, targetParent) && HasChildWithName(targetParent, src.Name))
                        src.Name = MakeUniqueChildName(targetParent, src.Name);

                    targetParent.AddChild(src);
                    pastedIds.Add(src.Id);
                    changed = true;
                }

                clipboardNodes.Clear();
                ClearCutHighlight();
            }
            else
            {
                for (int i = 0; i < clipboardNodes.Count; i++)
                {
                    VFSTreeNode src = clipboardNodes[i];
                    VFSTreeNode dest = src.NodeType == VFSNodeType.Disk ? modelRoot : targetParent;
                    if (dest != modelRoot && !dest.CanAcceptManualChildren)
                        continue;

                    VFSTreeNode clone = src.CloneSubtree(VFSDiskStore.AllocateId, convertRefChildToManual: true);
                    if (IsVirtualNamedNode(clone))
                        clone.Name = MakeUniqueChildName(dest, clone.Name);
                    dest.AddChild(clone);

                    if (clone.NodeType == VFSNodeType.ReferenceFolder)
                        VFSDiskStore.SyncWithAssetDatabase(modelRoot);

                    pastedIds.Add(clone.Id);
                    changed = true;
                }
            }

            if (changed)
            {
                if (targetParent != modelRoot)
                    SetExpanded(targetParent.Id, true);
                NotifyChanged();
                if (pastedIds.Count > 0)
                    SetSelection(pastedIds, TreeViewSelectionOptions.RevealAndFrame);
            }
        }

        private void DuplicateSelectedNodes()
        {
            List<VFSTreeNode> nodes = GetTopLevelSelectedNodes();
            if (!CanDuplicateNodes(nodes))
                return;

            var duplicatedIds = new List<int>();
            for (int i = 0; i < nodes.Count; i++)
            {
                VFSTreeNode src = nodes[i];
                VFSTreeNode parent = src.NodeType == VFSNodeType.Disk ? modelRoot : src.Parent;
                if (parent == null || (parent != modelRoot && !parent.CanAcceptManualChildren))
                    continue;

                VFSTreeNode clone = src.CloneSubtree(VFSDiskStore.AllocateId, convertRefChildToManual: true);
                if (IsVirtualNamedNode(clone))
                    clone.Name = MakeUniqueChildName(parent, clone.Name);
                parent.AddChild(clone);

                if (clone.NodeType == VFSNodeType.ReferenceFolder)
                    VFSDiskStore.SyncWithAssetDatabase(modelRoot);

                duplicatedIds.Add(clone.Id);
            }

            if (duplicatedIds.Count > 0)
            {
                NotifyChanged();
                SetSelection(duplicatedIds, TreeViewSelectionOptions.RevealAndFrame);
            }
        }

        private void DeleteSelectedNodes()
        {
            List<VFSTreeNode> nodes = GetTopLevelSelectedNodes();
            if (nodes.Count == 0)
                return;

            bool removedAny = false;
            for (int i = 0; i < nodes.Count; i++)
            {
                VFSTreeNode node = nodes[i];
                if (node.IsFromReferenceFolder)
                    continue;

                clipboardNodes.Remove(node);
                node.RemoveFromParent();
                removedAny = true;
            }

            if (clipboardNodes.Count == 0)
                ClearCutHighlight();

            if (removedAny)
            {
                SetSelection(Array.Empty<int>());
                NotifyChanged();
            }
        }

        // =====================================================================
        // 辅助方法
        // =====================================================================

        private List<VFSTreeNode> GetTopLevelSelectedNodes()
        {
            var raw = new List<VFSTreeNode>();
            IList<int> selected = GetSelection();
            if (selected != null)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    if (FindItem(selected[i], rootItem) is VFSTreeViewItem vfsItem)
                        raw.Add(vfsItem.Node);
                }
            }

            // 过滤掉祖先已被选中的子节点，防止重复操作
            var result = new List<VFSTreeNode>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                bool hasSelectedAncestor = false;
                for (int j = 0; j < raw.Count; j++)
                {
                    if (i != j && raw[i].IsDescendantOf(raw[j]))
                    {
                        hasSelectedAncestor = true;
                        break;
                    }
                }
                if (!hasSelectedAncestor)
                    result.Add(raw[i]);
            }
            return result;
        }

        private VFSTreeNode ResolveManualContainerForCurrentSelection()
        {
            IList<int> selected = GetSelection();
            if (selected != null && selected.Count > 0 && FindItem(selected[0], rootItem) is VFSTreeViewItem vfsItem)
                return ResolveManualContainer(vfsItem.Node);
            return null;
        }

        private VFSTreeNode ResolvePasteTargetForCurrentSelection()
        {
            if (CanPasteToRoot() && (GetSelection() == null || GetSelection().Count == 0))
                return modelRoot;

            VFSTreeNode container = ResolveManualContainerForCurrentSelection();
            if (container != null)
                return container;

            return CanPasteToRoot() ? modelRoot : null;
        }

        private static VFSTreeNode ResolveManualContainer(VFSTreeNode node)
        {
            if (node == null)
                return null;

            VFSTreeNode current = node.CanAcceptManualChildren ? node : node.Parent;
            while (current != null && current.NodeType != VFSNodeType.Root)
            {
                if (current.CanAcceptManualChildren)
                    return current;
                current = current.Parent;
            }
            return null;
        }

        private bool CanPasteToRoot()
        {
            if (!HasClipboardData || clipboardIsCut)
                return false;

            for (int i = 0; i < clipboardNodes.Count; i++)
            {
                if (clipboardNodes[i].NodeType == VFSNodeType.Disk)
                    return true;
            }
            return false;
        }

        private bool CanPasteInto(VFSTreeNode targetParent)
        {
            if (!HasClipboardData || targetParent == null)
                return false;

            if (targetParent == modelRoot)
                return CanPasteToRoot();

            if (!targetParent.CanAcceptManualChildren)
                return false;

            for (int i = 0; i < clipboardNodes.Count; i++)
            {
                VFSTreeNode src = clipboardNodes[i];
                if (src.NodeType == VFSNodeType.Disk && !clipboardIsCut)
                    return true;
                if (!clipboardIsCut || (!ReferenceEquals(src, targetParent) && !targetParent.IsDescendantOf(src)))
                    return true;
            }
            return false;
        }

        private static bool CanCutNodes(List<VFSTreeNode> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (!nodes[i].IsFromReferenceFolder && nodes[i].NodeType != VFSNodeType.Disk)
                    return true;
            }
            return false;
        }

        private static bool IsVirtualNamedNode(VFSTreeNode node) =>
            node.NodeType == VFSNodeType.Disk || node.NodeType == VFSNodeType.VirtualFolder;

        private static bool CanDeleteNodes(List<VFSTreeNode> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (!nodes[i].IsFromReferenceFolder)
                    return true;
            }
            return false;
        }

        private static bool CanDuplicateNodes(List<VFSTreeNode> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].NodeType == VFSNodeType.Disk ||
                    (nodes[i].Parent != null && nodes[i].Parent.CanAcceptManualChildren))
                {
                    return true;
                }
            }
            return false;
        }

        private void AddSubtreeIdsToCutHighlight(VFSTreeNode node)
        {
            cutHighlightIds.Add(node.Id);
            for (int i = 0; i < node.Children.Count; i++)
                AddSubtreeIdsToCutHighlight(node.Children[i]);
        }

        private void ClearCutHighlight()
        {
            cutHighlightIds.Clear();
            clipboardIsCut = false;
        }

        private void SelectAndBeginRename(int nodeId)
        {
            TreeViewItem item = FindItem(nodeId, rootItem);
            if (item != null)
            {
                SetSelection(new[] { nodeId }, TreeViewSelectionOptions.RevealAndFrame);
                BeginRename(item);
            }
        }

        private static void PingUnityAsset(string unityAssetPath)
        {
            UnityEngine.Object obj = AssetDatabase.LoadMainAssetAtPath(unityAssetPath);
            if (obj != null)
                EditorGUIUtility.PingObject(obj);
        }

        private void DrawSubAssetRowGUI(RowGUIArgs args, VFSSubAssetTreeViewItem subItem)
        {
            Rect fullRowRect = args.rowRect;
            if (Event.current.type == EventType.Repaint &&
                isMouseOverTree &&
                !args.selected &&
                fullRowRect.Contains(Event.current.mousePosition))
            {
                EditorGUI.DrawRect(fullRowRect, EditorGUIUtility.isProSkin ? HoverRowDarkOverlay : HoverRowLightOverlay);
            }

            Rect rect = fullRowRect;
            float indent = GetContentIndent(args.item);
            rect.x += indent;
            rect.width -= indent;

            Color prevColor = GUI.color;
            bool isParentCut = clipboardIsCut && subItem.ParentNode != null && cutHighlightIds.Contains(subItem.ParentNode.Id);
            float alpha = isParentCut ? 0.45f : (args.selected ? 1f : 0.88f);

            Texture icon = GetIconForSubAsset(subItem);
            float pingAlpha = GetPingAlpha(args.item.id);
            if (pingAlpha > 0f)
            {
                float textWidth = EditorStyles.label.CalcSize(new GUIContent(subItem.displayName)).x;
                float iconOffset = icon != null ? IconTotalOffset : 0f;
                DrawPingHighlight(fullRowRect, rect.x, iconOffset + textWidth, pingAlpha);
            }

            if (icon != null)
            {
                var iconRect = new Rect(rect.x, rect.y, IconWidth, IconWidth);
                GUI.color = new Color(prevColor.r, prevColor.g, prevColor.b, alpha);
                GUI.DrawTexture(iconRect, icon, ScaleMode.ScaleToFit);
                rect.x += IconTotalOffset;
                rect.width -= IconTotalOffset;
            }

            GUI.color = new Color(prevColor.r, prevColor.g, prevColor.b, alpha);
            var labelRect = new Rect(rect.x, rect.y - 1, rect.width, rect.height);
            GUI.Label(labelRect, subItem.displayName, EditorStyles.label);
            GUI.color = prevColor;
        }

        private void ShowSubAssetContextMenu(VFSSubAssetTreeViewItem subItem)
        {
            VFSTreeNode parentNode = subItem.ParentNode;
            bool canReveal = parentNode != null && !string.IsNullOrEmpty(parentNode.UnityAssetPath);

            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Create/Virtual Disk"), false, CreateNewDisk);
            menu.AddDisabledItem(new GUIContent("Create/Virtual Folder"));

            if (canReveal)
                menu.AddItem(new GUIContent("Show in Explorer"), false, () => RevealAssetInExplorer(parentNode.UnityAssetPath));
            else
                menu.AddDisabledItem(new GUIContent("Show in Explorer"));

            menu.AddDisabledItem(new GUIContent("Cut\tCtrl+X"));
            menu.AddDisabledItem(new GUIContent("Copy\tCtrl+C"));
            menu.AddDisabledItem(new GUIContent("Paste\tCtrl+V"));
            menu.AddDisabledItem(new GUIContent("Delete\tDel"));

            menu.AddSeparator("");
            menu.AddDisabledItem(new GUIContent("Rename\tF2"));
            menu.AddDisabledItem(new GUIContent("Duplicate\tCtrl+D"));

            menu.AddSeparator("");
            if (parentNode != null)
            {
                menu.AddItem(new GUIContent("Copy Path"), false, () =>
                {
                    string path = parentNode.GetVfsPath();
                    EditorGUIUtility.systemCopyBuffer = path;
                    Debug.Log($"[VFS] Copied path: {path}");
                });
            }
            else
            {
                menu.AddDisabledItem(new GUIContent("Copy Path"));
            }

            menu.AddDisabledItem(new GUIContent("Merge Bundle"));

            menu.ShowAsContext();
            Event.current.Use();
        }

        private static void PingSubAsset(VFSSubAssetTreeViewItem subItem)
        {
            UnityEngine.Object target = ResolveSubAssetObject(subItem);
            if (target != null)
            {
                EditorGUIUtility.PingObject(target);
                return;
            }

            if (subItem.ParentNode != null && !string.IsNullOrEmpty(subItem.ParentNode.UnityAssetPath))
                PingUnityAsset(subItem.ParentNode.UnityAssetPath);
        }

        private static UnityEngine.Object ResolveSubAssetObject(VFSSubAssetTreeViewItem subItem)
        {
            if (subItem == null)
                return null;

            if (subItem.Meta.InstanceId != 0)
            {
                UnityEngine.Object live = EditorUtility.InstanceIDToObject(subItem.Meta.InstanceId);
                if (live != null)
                    return live;
            }

            string path = subItem.ParentNode?.UnityAssetPath;
            if (string.IsNullOrEmpty(path))
                return null;

            UnityEngine.Object[] reps = AssetDatabase.LoadAllAssetRepresentationsAtPath(path);
            if (reps == null)
                return null;

            int matchedOrdinal = 0;
            for (int i = 0; i < reps.Length; i++)
            {
                UnityEngine.Object obj = reps[i];
                if (!IsDisplayableSubAsset(obj))
                    continue;

                if (string.Equals(obj.name, subItem.Meta.Name, StringComparison.Ordinal) &&
                    (subItem.Meta.AssetType == null || obj.GetType() == subItem.Meta.AssetType))
                {
                    if (matchedOrdinal == subItem.Meta.DuplicateOrdinal)
                        return obj;
                    matchedOrdinal++;
                }
            }
            return null;
        }

        private static Texture GetIconForSubAsset(VFSSubAssetTreeViewItem subItem)
        {
            if (subItem.Meta.InstanceId != 0)
            {
                UnityEngine.Object live = EditorUtility.InstanceIDToObject(subItem.Meta.InstanceId);
                if (live != null)
                {
                    Texture thumb = AssetPreview.GetMiniThumbnail(live);
                    if (thumb != null)
                        return thumb;
                }
            }

            if (subItem.Meta.AssetType != null)
            {
                Texture typeIcon = AssetPreview.GetMiniTypeThumbnail(subItem.Meta.AssetType);
                if (typeIcon != null)
                    return typeIcon;
            }

            if (subItem.ParentNode != null && !string.IsNullOrEmpty(subItem.ParentNode.UnityAssetPath))
                return AssetDatabase.GetCachedIcon(subItem.ParentNode.UnityAssetPath);

            return null;
        }

        private static VFSSubAssetMeta[] GetOrLoadSubAssets(string unityAssetPath)
        {
            string normalized = VFSUtility.NormalizeUnityPath(unityAssetPath);
            if (string.IsNullOrEmpty(normalized))
                return Array.Empty<VFSSubAssetMeta>();

            if (SubAssetCacheByPath.TryGetValue(normalized, out VFSSubAssetMeta[] cached))
                return cached;

            VFSSubAssetMeta[] loaded = ScanSubAssets(normalized);
            SubAssetCacheByPath[normalized] = loaded;
            return loaded;
        }

        private static VFSSubAssetMeta[] ScanSubAssets(string unityAssetPath)
        {
            string ext = Path.GetExtension(unityAssetPath);
            if (!string.IsNullOrEmpty(ext) && SkipSubAssetScanExtensions.Contains(ext))
                return Array.Empty<VFSSubAssetMeta>();

            // 普通贴图仅在 Sprite 模式下才包含 Sprite 子资产，跳过 Default/NormalMap 等贴图避免无谓加载像素
            if (!string.IsNullOrEmpty(ext) && TextureExtensions.Contains(ext))
            {
                if (AssetImporter.GetAtPath(unityAssetPath) is TextureImporter texImporter &&
                    texImporter.textureType != TextureImporterType.Sprite)
                {
                    return Array.Empty<VFSSubAssetMeta>();
                }
            }

            UnityEngine.Object[] reps = AssetDatabase.LoadAllAssetRepresentationsAtPath(unityAssetPath);
            if (reps == null || reps.Length == 0)
                return Array.Empty<VFSSubAssetMeta>();

            var filtered = new List<UnityEngine.Object>(reps.Length);
            for (int i = 0; i < reps.Length; i++)
            {
                if (IsDisplayableSubAsset(reps[i]))
                    filtered.Add(reps[i]);
            }

            if (filtered.Count == 0)
                return Array.Empty<VFSSubAssetMeta>();

            filtered.Sort((a, b) =>
            {
                int cmp = string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0)
                    return cmp;
                cmp = string.Compare(a.GetType().Name, b.GetType().Name, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0)
                    return cmp;
                return a.GetInstanceID().CompareTo(b.GetInstanceID());
            });

            var result = new VFSSubAssetMeta[filtered.Count];
            var duplicateCounter = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < filtered.Count; i++)
            {
                UnityEngine.Object obj = filtered[i];
                Type type = obj.GetType();
                string key = $"{obj.name}|{type.FullName}";
                duplicateCounter.TryGetValue(key, out int ordinal);
                duplicateCounter[key] = ordinal + 1;

                result[i] = new VFSSubAssetMeta(obj.name, type.Name, type, ordinal, obj.GetInstanceID());
            }

            return result;
        }

        private static bool IsDisplayableSubAsset(UnityEngine.Object obj)
        {
            if (obj == null)
                return false;
            if ((obj.hideFlags & HideFlags.HideInHierarchy) != 0)
                return false;
            if (AssetDatabase.IsMainAsset(obj))
                return false;
            if (obj is Component)
                return false;

            // 过滤 AnimatorController 内部状态机对象，保留用户嵌套的真实子资产（如 AnimationClip）
            string fullTypeName = obj.GetType().FullName;
            if (!string.IsNullOrEmpty(fullTypeName) &&
                (fullTypeName.StartsWith("UnityEditor.Animations.AnimatorState", StringComparison.Ordinal) ||
                 fullTypeName.Equals("UnityEditor.Animations.AnimatorTransition", StringComparison.Ordinal) ||
                 fullTypeName.Equals("UnityEditor.Animations.BlendTree", StringComparison.Ordinal)))
            {
                return false;
            }

            return true;
        }

        private int AllocateStableSubAssetId(int parentNodeId, VFSSubAssetMeta meta)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)parentNodeId) * 16777619u;
                string key = $"{meta.Name}|{meta.TypeName}|{meta.DuplicateOrdinal}";
                for (int i = 0; i < key.Length; i++)
                    hash = (hash ^ key[i]) * 16777619u;

                int id = -(int)((hash & 0x7FFFFFFEu) + 1u);
                while (id >= 0 || !usedSubAssetIds.Add(id))
                    id = id <= int.MinValue + 1 ? -1 : id - 1;
                return id;
            }
        }

        private static void RevealAssetInExplorer(string unityAssetPath)
        {
            if (string.IsNullOrEmpty(unityAssetPath))
                return;

            string fullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, unityAssetPath);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
                EditorUtility.RevealInFinder(fullPath);
            else
                EditorUtility.RevealInFinder(unityAssetPath);
        }

        private static VFSTreeNode ResolveDropTarget(TreeViewItem parentItem)
        {
            if (!(parentItem is VFSTreeViewItem vfsItem))
                return null;

            VFSTreeNode node = vfsItem.Node;
            if (node.IsFromReferenceFolder ||
                node.NodeType == VFSNodeType.ReferenceFolder ||
                node.NodeType == VFSNodeType.ReferenceSubFolder)
            {
                return null;
            }

            return ResolveManualContainer(node);
        }

        private static bool HasChildWithName(VFSTreeNode parent, string name) =>
            HasSiblingWithName(parent, name, exclude: null);

        private static bool HasSiblingWithName(VFSTreeNode parent, string name, VFSTreeNode exclude)
        {
            if (parent == null)
                return false;

            for (int i = 0; i < parent.Children.Count; i++)
            {
                VFSTreeNode child = parent.Children[i];
                if (ReferenceEquals(child, exclude))
                    continue;
                if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string MakeUniqueChildName(VFSTreeNode parent, string baseName, VFSTreeNode exclude = null)
        {
            if (!HasSiblingWithName(parent, baseName, exclude))
                return baseName;

            int index = 1;
            string candidate = $"{baseName} ({index})";
            while (HasSiblingWithName(parent, candidate, exclude))
            {
                index++;
                candidate = $"{baseName} ({index})";
            }
            return candidate;
        }

        private static string SanitizeNodeName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;
            return rawName.Trim().Replace('/', '_').Replace('\\', '_');
        }

        private void NotifyChanged()
        {
            modelRoot.SortChildrenRecursive();
            modelRoot.ValidateTreeConflicts();
            Reload();
            onTreeModified?.Invoke();
        }
    }
}
