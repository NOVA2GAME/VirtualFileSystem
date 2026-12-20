using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Nova.VFS.Editor
{
    internal enum VFSReferenceFilterKind
    {
        Any = 0,
        Asset = 1,
        Scene = 2,
        RawFile = 3
    }

    /// <summary>
    /// VFS 专属资源选择弹窗（由 VFSAssetReferenceDrawer 的 Picker 按钮弹出）：
    /// 展示已纳入 VFS 的 Disk / 目录树，自动按目标类型过滤，支持主资产与子资产（如 Multiple Sprite / FBX 动画片段）选择。
    /// </summary>
    internal sealed class VFSAssetPickerWindow : PopupWindowContent
    {
        private readonly Type expectedType;
        private readonly VFSReferenceFilterKind filterKind;
        private readonly string currentGuid;
        private readonly string currentSubAssetName;
        private readonly Action<string, string> onSelected;

        private readonly TreeViewState treeState = new TreeViewState();
        private SearchField searchField;
        private PickerTreeView treeView;
        private bool focusSearchNextFrame = true;

        public VFSAssetPickerWindow(
            Type expectedType,
            VFSReferenceFilterKind filterKind,
            string currentGuid,
            string currentSubAssetName,
            Action<string, string> onSelected)
        {
            this.expectedType = expectedType ?? typeof(UnityEngine.Object);
            this.filterKind = filterKind;
            this.currentGuid = currentGuid ?? string.Empty;
            this.currentSubAssetName = currentSubAssetName ?? string.Empty;
            this.onSelected = onSelected;
        }

        public override Vector2 GetWindowSize() => new Vector2(360f, 400f);

        public override void OnOpen()
        {
            VFSDiskStore.SyncWithAssetDatabase();
            searchField = new SearchField();
            treeView = new PickerTreeView(
                treeState,
                VFSDiskStore.Root,
                expectedType,
                filterKind,
                currentGuid,
                currentSubAssetName,
                (guid, subName) =>
                {
                    onSelected?.Invoke(guid, subName);
                    editorWindow?.Close();
                });

            searchField.downOrUpArrowKeyPressed += treeView.SetFocusAndEnsureSelectedItem;
            treeView.ExpandAll();
            focusSearchNextFrame = true;
        }

        public override void OnGUI(Rect rect)
        {
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                editorWindow?.Close();
                Event.current.Use();
                return;
            }

            float toolbarH = EditorStyles.toolbar.fixedHeight > 0 ? EditorStyles.toolbar.fixedHeight : 20f;
            float footerH = EditorGUIUtility.singleLineHeight + 6f;

            // 1. 顶部搜索栏
            var toolbarRect = new Rect(rect.x, rect.y, rect.width, toolbarH);
            GUI.Box(toolbarRect, GUIContent.none, EditorStyles.toolbar);

            var searchRect = new Rect(toolbarRect.x + 6f, toolbarRect.y + 2f, toolbarRect.width - 12f, toolbarH - 4f);
            if (focusSearchNextFrame)
            {
                focusSearchNextFrame = false;
                searchField.SetFocus();
            }
            treeView.searchString = searchField.OnGUI(searchRect, treeView.searchString);

            // 2. 中间 VFS 目录树
            var treeRect = new Rect(rect.x, toolbarRect.yMax, rect.width, rect.height - toolbarH - footerH);
            treeView.OnGUI(treeRect);

            // 3. 底部状态栏（显示当前选中项的物理路径或类型过滤说明）
            var footerRect = new Rect(rect.x, treeRect.yMax, rect.width, footerH);
            Color bg = EditorGUIUtility.isProSkin ? new Color(0.18f, 0.18f, 0.18f, 1f) : new Color(0.82f, 0.82f, 0.82f, 1f);
            Color border = EditorGUIUtility.isProSkin ? new Color(0.10f, 0.10f, 0.10f, 1f) : new Color(0.65f, 0.65f, 0.65f, 1f);
            EditorGUI.DrawRect(footerRect, bg);
            EditorGUI.DrawRect(new Rect(footerRect.x, footerRect.y, footerRect.width, 1f), border);

            string footerText = treeView.GetFooterText();
            var labelRect = new Rect(footerRect.x + 6f, footerRect.y + 3f, footerRect.width - 12f, EditorGUIUtility.singleLineHeight);
            EditorGUI.LabelField(labelRect, footerText, EditorStyles.miniLabel);
        }

        private sealed class PickerItem : TreeViewItem
        {
            public bool IsSelectable;
            public bool IsNoneItem;
            public bool IsDisk;
            public bool IsSubAsset;
            public string Guid;
            public string SubAssetName;
            public string UnityAssetPath;
            public Texture Icon;

            public PickerItem(int id, int depth, string displayName) : base(id, depth, displayName)
            {
            }
        }

        private sealed class PickerTreeView : TreeView
        {
            private readonly VFSTreeNode modelRoot;
            private readonly Type expectedType;
            private readonly VFSReferenceFilterKind filterKind;
            private readonly string initialGuid;
            private readonly string initialSubAssetName;
            private readonly Action<string, string> onSelect;

            private int nextId = 1;
            private int initialSelectId = -1;

            public PickerTreeView(
                TreeViewState state,
                VFSTreeNode modelRoot,
                Type expectedType,
                VFSReferenceFilterKind filterKind,
                string initialGuid,
                string initialSubAssetName,
                Action<string, string> onSelect)
                : base(state)
            {
                this.modelRoot = modelRoot;
                this.expectedType = expectedType;
                this.filterKind = filterKind;
                this.initialGuid = initialGuid;
                this.initialSubAssetName = initialSubAssetName;
                this.onSelect = onSelect;
                showBorder = false;
                showAlternatingRowBackgrounds = false;
                Reload();

                if (initialSelectId > 0)
                    SetSelection(new[] { initialSelectId }, TreeViewSelectionOptions.RevealAndFrame);
            }

            public string GetFooterText()
            {
                IList<int> sel = GetSelection();
                if (sel != null && sel.Count > 0 && FindItem(sel[0], rootItem) is PickerItem item)
                {
                    if (item.IsNoneItem)
                        return "Clear Reference";
                    if (!string.IsNullOrEmpty(item.UnityAssetPath))
                        return string.IsNullOrEmpty(item.SubAssetName)
                            ? item.UnityAssetPath
                            : $"{item.UnityAssetPath} [{item.SubAssetName}]";
                }

                string filterDesc = filterKind == VFSReferenceFilterKind.RawFile
                    ? "RawFile"
                    : filterKind == VFSReferenceFilterKind.Scene
                        ? "SceneAsset"
                        : expectedType.Name;
                return $"VFS Filter: {filterDesc}";
            }

            protected override TreeViewItem BuildRoot()
            {
                nextId = 1;
                initialSelectId = -1;

                var root = new TreeViewItem(0, -1, "Root");

                // 顶部 None 清除项
                var noneItem = new PickerItem(nextId++, 0, "None")
                {
                    IsSelectable = true,
                    IsNoneItem = true,
                    Guid = string.Empty,
                    SubAssetName = string.Empty
                };
                root.AddChild(noneItem);
                if (string.IsNullOrEmpty(initialGuid))
                    initialSelectId = noneItem.id;

                if (modelRoot != null)
                {
                    for (int i = 0; i < modelRoot.Children.Count; i++)
                    {
                        PickerItem diskItem = BuildFilteredSubtree(modelRoot.Children[i], 0);
                        if (diskItem != null)
                            root.AddChild(diskItem);
                    }
                }

                if (!root.hasChildren)
                    root.children = new List<TreeViewItem>();

                return root;
            }

            private PickerItem BuildFilteredSubtree(VFSTreeNode node, int depth)
            {
                if (node == null || node.IsMissingAsset)
                    return null;

                if (node.IsFolder)
                {
                    var matchingChildren = new List<PickerItem>();
                    for (int i = 0; i < node.Children.Count; i++)
                    {
                        PickerItem childItem = BuildFilteredSubtree(node.Children[i], depth + 1);
                        if (childItem != null)
                            matchingChildren.Add(childItem);
                    }

                    if (matchingChildren.Count == 0)
                        return null;

                    Texture folderIcon = node.NodeType == VFSNodeType.Disk
                        ? EditorGUIUtility.FindTexture("FolderFavorite Icon") ?? EditorGUIUtility.FindTexture("d_Folder Icon")
                        : EditorGUIUtility.FindTexture("d_Folder Icon") ?? EditorGUIUtility.FindTexture("Folder Icon");

                    var folderItem = new PickerItem(nextId++, depth, node.Name)
                    {
                        IsSelectable = false,
                        IsDisk = node.NodeType == VFSNodeType.Disk,
                        Icon = folderIcon
                    };

                    for (int i = 0; i < matchingChildren.Count; i++)
                        folderItem.AddChild(matchingChildren[i]);

                    return folderItem;
                }

                return BuildLeafMatchItem(node, depth);
            }

            private PickerItem BuildLeafMatchItem(VFSTreeNode node, int depth)
            {
                if (string.IsNullOrEmpty(node.Guid) || string.IsNullOrEmpty(node.UnityAssetPath))
                    return null;

                if (filterKind == VFSReferenceFilterKind.Scene)
                {
                    if (node.NodeType != VFSNodeType.Scene)
                        return null;
                    return CreateSelectableItem(node, depth, node.Name, string.Empty, isSubAsset: false,
                        AssetDatabase.GetCachedIcon(node.UnityAssetPath));
                }

                if (filterKind == VFSReferenceFilterKind.RawFile)
                {
                    if (!node.ExportsRawFile)
                        return null;
                    Texture rawIcon = node.IsAutoRaw
                        ? EditorGUIUtility.FindTexture("DefaultAsset Icon")
                        : (AssetDatabase.GetCachedIcon(node.UnityAssetPath) ?? EditorGUIUtility.FindTexture("DefaultAsset Icon"));
                    return CreateSelectableItem(node, depth, node.Name, string.Empty, isSubAsset: false, rawIcon);
                }

                if (filterKind == VFSReferenceFilterKind.Asset && !node.ExportsUnityAsset)
                    return null;

                if (expectedType == typeof(UnityEngine.Object))
                {
                    return CreateSelectableItem(node, depth, node.Name, string.Empty, isSubAsset: false,
                        AssetDatabase.GetCachedIcon(node.UnityAssetPath));
                }

                Type mainType = AssetDatabase.GetMainAssetTypeAtPath(node.UnityAssetPath);
                bool mainMatches = mainType != null && expectedType.IsAssignableFrom(mainType);

                // Prefab 上的组件类型（如 VFSAssetReference<Button> / VFSAssetReference<MyMonoBehaviour>）
                if (!mainMatches && typeof(Component).IsAssignableFrom(expectedType) && mainType == typeof(GameObject))
                {
                    UnityEngine.Object comp = AssetDatabase.LoadAssetAtPath(node.UnityAssetPath, expectedType);
                    if (comp != null)
                    {
                        return CreateSelectableItem(node, depth, node.Name, string.Empty, isSubAsset: false,
                            AssetDatabase.GetCachedIcon(node.UnityAssetPath));
                    }
                    return null;
                }

                // 检查子资产匹配（例如 Multiple Sprite 图集、FBX 内的 AnimationClip / Mesh / Material）
                List<UnityEngine.Object> matchingSubAssets = CollectMatchingSubAssets(node.UnityAssetPath, mainType);

                if (mainMatches && matchingSubAssets.Count == 0)
                {
                    return CreateSelectableItem(node, depth, node.Name, string.Empty, isSubAsset: false,
                        AssetDatabase.GetCachedIcon(node.UnityAssetPath));
                }

                if (!mainMatches && matchingSubAssets.Count == 0)
                    return null;

                // 仅有一个同名 Sprite 子资产（如 Single 模式 Sprite）：直接作为单行可选，无需展开二级节点
                if (!mainMatches &&
                    matchingSubAssets.Count == 1 &&
                    string.Equals(matchingSubAssets[0].name, node.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return CreateSelectableItem(node, depth, node.Name, matchingSubAssets[0].name, isSubAsset: true,
                        AssetPreview.GetMiniThumbnail(matchingSubAssets[0]) ?? AssetDatabase.GetCachedIcon(node.UnityAssetPath));
                }

                // 主资产下有多个匹配子资产：主节点做父项，子资产作为可展开子项
                var parentItem = new PickerItem(nextId++, depth, node.Name)
                {
                    IsSelectable = mainMatches,
                    Guid = node.Guid,
                    SubAssetName = string.Empty,
                    UnityAssetPath = node.UnityAssetPath,
                    Icon = AssetDatabase.GetCachedIcon(node.UnityAssetPath)
                };

                if (mainMatches && IsCurrentSelection(node.Guid, string.Empty))
                    initialSelectId = parentItem.id;

                for (int i = 0; i < matchingSubAssets.Count; i++)
                {
                    UnityEngine.Object sub = matchingSubAssets[i];
                    Texture subIcon = AssetPreview.GetMiniThumbnail(sub) ?? AssetDatabase.GetCachedIcon(node.UnityAssetPath);
                    PickerItem subItem = CreateSelectableItem(node, depth + 1, sub.name, sub.name, isSubAsset: true, subIcon);
                    parentItem.AddChild(subItem);
                }

                return parentItem;
            }

            private List<UnityEngine.Object> CollectMatchingSubAssets(string unityAssetPath, Type mainType)
            {
                var matches = new List<UnityEngine.Object>();
                if (mainType == null || typeof(Component).IsAssignableFrom(expectedType))
                    return matches;

                // 仅对可能含子资产的类型执行全量表示扫描，避免对普通 Prefab/ScriptableObject 产生额外开销
                bool mayContainSubAssets =
                    mainType == typeof(Texture2D) ||
                    mainType == typeof(GameObject) ||
                    mainType == typeof(UnityEditor.DefaultAsset) ||
                    expectedType == typeof(Sprite) ||
                    expectedType == typeof(AnimationClip) ||
                    expectedType == typeof(Mesh) ||
                    expectedType == typeof(Avatar) ||
                    expectedType == typeof(Material);

                if (!mayContainSubAssets)
                    return matches;

                UnityEngine.Object[] reps = AssetDatabase.LoadAllAssetRepresentationsAtPath(unityAssetPath);
                if (reps == null)
                    return matches;

                for (int i = 0; i < reps.Length; i++)
                {
                    UnityEngine.Object obj = reps[i];
                    if (obj != null && expectedType.IsInstanceOfType(obj))
                        matches.Add(obj);
                }
                return matches;
            }

            private PickerItem CreateSelectableItem(
                VFSTreeNode node,
                int depth,
                string displayName,
                string subAssetName,
                bool isSubAsset,
                Texture icon)
            {
                var item = new PickerItem(nextId++, depth, displayName)
                {
                    IsSelectable = true,
                    IsSubAsset = isSubAsset,
                    Guid = node.Guid,
                    SubAssetName = subAssetName ?? string.Empty,
                    UnityAssetPath = node.UnityAssetPath,
                    Icon = icon
                };

                if (IsCurrentSelection(item.Guid, item.SubAssetName))
                    initialSelectId = item.id;

                return item;
            }

            private bool IsCurrentSelection(string guid, string subAssetName)
            {
                return string.Equals(guid, initialGuid, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(subAssetName ?? string.Empty, initialSubAssetName ?? string.Empty, StringComparison.Ordinal);
            }

            protected override void RowGUI(RowGUIArgs args)
            {
                if (!(args.item is PickerItem item))
                {
                    base.RowGUI(args);
                    return;
                }

                Rect rect = args.rowRect;
                float indent = GetContentIndent(args.item);
                rect.x += indent;
                rect.width -= indent;

                if (item.Icon != null)
                {
                    GUI.DrawTexture(new Rect(rect.x, rect.y + 1f, 16f, 16f), item.Icon, ScaleMode.ScaleToFit);
                    rect.x += 20f;
                    rect.width -= 20f;
                }

                GUIStyle style = item.IsDisk ? EditorStyles.boldLabel : EditorStyles.label;
                GUI.Label(rect, item.displayName, style);
            }

            protected override void SingleClickedItem(int id)
            {
                if (!(FindItem(id, rootItem) is PickerItem item))
                    return;

                if (item.IsSelectable)
                {
                    // 若该项同时拥有子资产（主资产也可被选），单击仅选中/展开，双击确认，避免想展开子资产时误关闭弹窗
                    if (item.hasChildren)
                        return;

                    onSelect?.Invoke(item.Guid, item.SubAssetName);
                }
                else
                {
                    SetExpanded(id, !IsExpanded(id));
                }
            }

            protected override void DoubleClickedItem(int id)
            {
                if (FindItem(id, rootItem) is PickerItem item && item.IsSelectable)
                    onSelect?.Invoke(item.Guid, item.SubAssetName);
            }

            protected override void KeyEvent()
            {
                Event evt = Event.current;
                if (evt == null || evt.type != EventType.KeyDown)
                    return;

                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    IList<int> sel = GetSelection();
                    if (sel != null && sel.Count > 0 && FindItem(sel[0], rootItem) is PickerItem item && item.IsSelectable)
                    {
                        onSelect?.Invoke(item.Guid, item.SubAssetName);
                        evt.Use();
                    }
                }
            }
        }
    }
}
