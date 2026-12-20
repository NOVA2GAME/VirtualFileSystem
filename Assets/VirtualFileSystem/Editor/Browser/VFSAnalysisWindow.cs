using System;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS 构建与分析窗口（菜单：VFS/构建与分析）：
    /// Tab 0：构建与部署（应用/资源版本构建、试算分析入口、全应用历史版本仓库、全量与差量导出、随包状态）
    /// Tab 1：依赖与分包分析（分类统计、体积分布、强引用告警、多列排序包表与上下游依赖链检视）
    /// </summary>
    public sealed class VFSAnalysisWindow : EditorWindow
    {
        [MenuItem("VFS/构建与分析", priority = 2)]
        public static VFSAnalysisWindow OpenWindow()
        {
            VFSAnalysisWindow window = GetWindow<VFSAnalysisWindow>("VFS 构建与分析");
            window.minSize = new Vector2(760f, 500f);
            window.Show();
            return window;
        }

        public static void UpdateGroupingResultIfOpen(VFSGroupingResult result)
        {
            if (result == null)
                return;

            VFSAnalysisWindow[] windows = Resources.FindObjectsOfTypeAll<VFSAnalysisWindow>();
            for (int i = 0; i < windows.Length; i++)
                windows[i].SetGroupingResult(result);
        }

        [SerializeField] private int selectedTab;

        private VFSAnalysisPanel analysisPanel;
        private VFSBuildDeployPanel buildDeployPanel;

        private void OnEnable()
        {
            titleContent = new GUIContent("VFS 构建与分析");
            wantsMouseMove = true;
            selectedTab = Mathf.Clamp(selectedTab, 0, 1);
            EnsurePanels();
        }

        private void EnsurePanels()
        {
            if (analysisPanel == null)
                analysisPanel = new VFSAnalysisPanel(Repaint);
            if (buildDeployPanel == null)
            {
                buildDeployPanel = new VFSBuildDeployPanel(
                    Repaint,
                    onDryRunAnalyzed: result =>
                    {
                        SetGroupingResult(result);
                        selectedTab = 1;
                        Repaint();
                    },
                    getLastAnalyzedTime: () => analysisPanel?.LastAnalyzedAtLocal);
            }
        }

        public void SetGroupingResult(VFSGroupingResult result)
        {
            EnsurePanels();
            analysisPanel.SetGroupingResult(result);
        }

        private void OnGUI()
        {
            EnsurePanels();

            bool hasAnalysis = analysisPanel.LastAnalyzedAtLocal.HasValue;
            if (!hasAnalysis && selectedTab == 1)
                selectedTab = 0;

            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Toggle(selectedTab == 0, "构建与部署", EditorStyles.toolbarButton, GUILayout.ExpandWidth(true)))
                selectedTab = 0;

            using (new EditorGUI.DisabledScope(!hasAnalysis))
            {
                if (GUILayout.Toggle(selectedTab == 1, "依赖与分包分析", EditorStyles.toolbarButton, GUILayout.ExpandWidth(true)) && hasAnalysis)
                    selectedTab = 1;
            }
            EditorGUILayout.EndHorizontal();

            selectedTab = Mathf.Clamp(selectedTab, 0, 1);
            if (selectedTab == 0)
                buildDeployPanel.OnGUI();
            else
                analysisPanel.OnGUI();
        }
    }
}
