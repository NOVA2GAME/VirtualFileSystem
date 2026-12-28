using System.IO;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS 资源目录树配置窗口（菜单：VFS/虚拟文件系统）：
    /// 专注虚拟磁盘与资产目录树配置、搜索与 Editor 运行后端切换；
    /// 依赖分析与构建部署合并在独立窗口 VFSAnalysisWindow（菜单：VFS/构建与分析）。
    /// </summary>
    public sealed class VFSBrowser : EditorWindow
    {
        [MenuItem("VFS/虚拟文件系统", priority = 1)]
        public static void OpenWindow()
        {
            VFSBrowser window = GetWindow<VFSBrowser>("VFS 虚拟文件系统");
            window.minSize = new Vector2(360f, 320f);
        }

        [SerializeField] private TreeViewState treeState;

        private SearchField searchField;
        private VFSTreeView treeView;

        private void OnEnable()
        {
            wantsMouseMove = true;
            wantsMouseEnterLeaveWindow = true;

            if (treeState == null)
                treeState = new TreeViewState();

            VFSDiskStore.LoadAll();
            VFSTreeView.ClearSubAssetCache();
            InitializeTree();
        }

        internal VFSTreeNode CurrentTreeRoot => treeView?.ModelRoot;

        public void NotifyExternalTreeChanged()
        {
            if (treeView != null)
                treeView.SetRoot(VFSDiskStore.Root);
            Repaint();
        }

        private void InitializeTree()
        {
            treeView = new VFSTreeView(
                treeState,
                VFSDiskStore.Root,
                onTreeModified: () =>
                {
                    VFSDiskStore.SaveAll(treeView.ModelRoot);
                    Repaint();
                },
                onSelectionChanged: Repaint);

            searchField = new SearchField();
            searchField.downOrUpArrowKeyPressed += treeView.SetFocusAndEnsureSelectedItem;
        }

        private void OnGUI()
        {
            DrawResourceTreeTab();
        }

        private void DrawResourceTreeTab()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            Texture plusIcon = EditorGUIUtility.FindTexture("d_Toolbar Plus") ?? EditorGUIUtility.IconContent("d_Toolbar Plus")?.image;
            var addDiskContent = new GUIContent(plusIcon, "新建虚拟磁盘");
            if (GUILayout.Button(addDiskContent, EditorStyles.toolbarButton, GUILayout.Width(28f)))
                treeView.CreateNewDisk();

            Rect searchRect = GUILayoutUtility.GetRect(150f, 18f, GUILayout.ExpandWidth(true));
            searchRect.x += 2f;
            searchRect.width = Mathf.Max(20f, searchRect.width - 4f);
            searchRect.y += 2f;
            treeView.searchString = searchField.OnGUI(searchRect, treeView.searchString);

            DrawEditorBackendToolbarToggle();
            EditorGUILayout.EndHorizontal();

            Rect viewRect = EditorGUILayout.GetControlRect(false, GUILayout.ExpandHeight(true));
            treeView.OnGUI(viewRect);

            int conflicts = VFSDiskStore.Root.ValidateTreeConflicts();
            if (conflicts > 0)
                DrawConflictWarningBar(conflicts);

            DrawSelectedAssetPathBar();
        }

        private static void DrawEditorBackendToolbarToggle()
        {
            bool useRuntime = VFSEditorSettings.UseRuntimeBundleInEditor;
            Texture backendIcon = EditorGUIUtility.FindTexture("d_SignalReceiver Icon")
                ?? EditorGUIUtility.IconContent("d_SignalReceiver Icon")?.image
                ?? EditorGUIUtility.IconContent("SignalReceiver Icon")?.image;

            string tooltip = useRuntime
                ? "Editor 后端: 真实 AB / 远端（已启用，点击切回 AssetDatabase 模拟）"
                : "Editor 后端: AssetDatabase 模拟（点击切换为真实 AB / 远端）";

            var content = backendIcon != null
                ? new GUIContent(backendIcon, tooltip)
                : new GUIContent("AB", tooltip);

            Color prevContentColor = GUI.contentColor;
            Color prevBgColor = GUI.backgroundColor;
            if (useRuntime)
            {
                GUI.contentColor = new Color(1f, 0.65f, 0.18f, 1f);
                GUI.backgroundColor = new Color(1f, 0.65f, 0.18f, 1f);
            }

            bool nextUseRuntime = GUILayout.Toggle(useRuntime, content, EditorStyles.toolbarButton, GUILayout.Width(28f));

            GUI.contentColor = prevContentColor;
            GUI.backgroundColor = prevBgColor;

            if (nextUseRuntime != useRuntime)
                VFSEditorSettings.UseRuntimeBundleInEditor = nextUseRuntime;
        }

        private void DrawConflictWarningBar(int conflicts)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            Texture warnIcon = EditorGUIUtility.IconContent("console.erroricon.sml")?.image;
            var msgContent = new GUIContent(
                $" 检测到 {conflicts} 处同目录重名冲突（不区分大小写），请通过子虚拟目录区分后再构建。",
                warnIcon);
            EditorGUILayout.LabelField(msgContent, EditorStyles.miniLabel, GUILayout.Height(18f));
            if (GUILayout.Button("Fix", EditorStyles.miniButton, GUILayout.Width(44f), GUILayout.Height(18f)))
                treeView?.PingFirstConflictNode();
            EditorGUILayout.EndHorizontal();
        }

        private void DrawSelectedAssetPathBar()
        {
            string displayPath = string.Empty;
            string unityAssetPath = string.Empty;
            Texture icon = null;
            if (treeView != null)
                treeView.TryGetPrimarySelectedPreview(out displayPath, out unityAssetPath, out icon);

            Rect barRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight + 4f);
            Color bg = EditorGUIUtility.isProSkin
                ? new Color(0.18f, 0.18f, 0.18f, 1f)
                : new Color(0.82f, 0.82f, 0.82f, 1f);
            Color border = EditorGUIUtility.isProSkin
                ? new Color(0.11f, 0.11f, 0.11f, 1f)
                : new Color(0.65f, 0.65f, 0.65f, 1f);

            EditorGUI.DrawRect(barRect, bg);
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.y, barRect.width, 1f), border);
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.yMax - 1f, barRect.width, 1f), border);

            if (!string.IsNullOrEmpty(displayPath))
            {
                Rect contentRect = new Rect(barRect.x + 6f, barRect.y + 2f, barRect.width - 12f, EditorGUIUtility.singleLineHeight);
                if (icon != null)
                {
                    GUI.DrawTexture(new Rect(contentRect.x, contentRect.y + 1, 16f, 16f), icon, ScaleMode.ScaleToFit);
                    contentRect.x += 20f;
                    contentRect.width -= 20f;
                }
                EditorGUI.LabelField(contentRect, displayPath, EditorStyles.miniLabel);

                Event evt = Event.current;
                if (evt != null && evt.type == EventType.ContextClick && barRect.Contains(evt.mousePosition))
                {
                    string copyTarget = !string.IsNullOrEmpty(unityAssetPath) ? unityAssetPath : displayPath;
                    var menu = new GenericMenu();
                    menu.AddItem(new GUIContent("Copy Asset Path"), false, () =>
                    {
                        EditorGUIUtility.systemCopyBuffer = copyTarget;
                        Debug.Log($"[VFS] Copied asset path: {copyTarget}");
                    });
                    if (!string.IsNullOrEmpty(unityAssetPath))
                    {
                        menu.AddItem(new GUIContent("Show in Explorer"), false, () =>
                        {
                            string fullPath = Path.GetFullPath(Path.Combine(VFSEditorPaths.ProjectRootPath, unityAssetPath));
                            EditorUtility.RevealInFinder(fullPath);
                        });
                    }
                    menu.ShowAsContext();
                    evt.Use();
                }
            }
        }
    }
}
