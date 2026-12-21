using System;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS 构建与分析窗口（菜单：VFS/构建与分析）：
    /// Tab 0：构建与部署（应用/资源版本构建、试算分析入口、全应用历史版本仓库、全量与差量导出、随包状态）
    /// Tab 1：依赖与分包分析（分类统计、体积分布、强引用告警、多列排序包表与上下游依赖链检视）
    /// Tab 2：启动配置（StreamingAssets/Nova/vfs_config.xml 可视化编辑与保存）
    /// </summary>
    public sealed class VFSAnalysisWindow : EditorWindow
    {
        private const int TabBuildDeploy = 0;
        private const int TabAnalysis = 1;
        private const int TabBootConfig = 2;

        [MenuItem("VFS/构建与分析", priority = 2)]
        public static VFSAnalysisWindow OpenWindow()
        {
            VFSAnalysisWindow window = GetWindow<VFSAnalysisWindow>("VFS 构建与分析");
            window.minSize = new Vector2(760f, 500f);
            window.Show();
            return window;
        }

        [MenuItem("VFS/启动配置", priority = 3)]
        public static VFSAnalysisWindow OpenBootConfigTab()
        {
            VFSAnalysisWindow window = OpenWindow();
            window.selectedTab = TabBootConfig;
            window.EnsurePanels();
            window.Repaint();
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
        private VFSBootConfigPanel bootConfigPanel;

        private void OnEnable()
        {
            titleContent = new GUIContent("VFS 构建与分析");
            wantsMouseMove = true;
            selectedTab = Mathf.Clamp(selectedTab, TabBuildDeploy, TabBootConfig);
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
                        selectedTab = TabAnalysis;
                        Repaint();
                    },
                    getLastAnalyzedTime: () => analysisPanel?.LastAnalyzedAtLocal);
            }
            if (bootConfigPanel == null)
                bootConfigPanel = new VFSBootConfigPanel(Repaint);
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
            if (!hasAnalysis && selectedTab == TabAnalysis)
                selectedTab = TabBuildDeploy;

            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Toggle(selectedTab == TabBuildDeploy, "构建与部署", EditorStyles.toolbarButton, GUILayout.ExpandWidth(true)))
                selectedTab = TabBuildDeploy;

            using (new EditorGUI.DisabledScope(!hasAnalysis))
            {
                if (GUILayout.Toggle(selectedTab == TabAnalysis, "依赖与分包分析", EditorStyles.toolbarButton, GUILayout.ExpandWidth(true)) && hasAnalysis)
                    selectedTab = TabAnalysis;
            }

            string bootTabTitle = bootConfigPanel.IsDirty ? "启动配置 *" : "启动配置";
            if (GUILayout.Toggle(selectedTab == TabBootConfig, bootTabTitle, EditorStyles.toolbarButton, GUILayout.ExpandWidth(true)))
                selectedTab = TabBootConfig;

            EditorGUILayout.EndHorizontal();

            selectedTab = Mathf.Clamp(selectedTab, TabBuildDeploy, TabBootConfig);
            if (selectedTab == TabBuildDeploy)
                buildDeployPanel.OnGUI();
            else if (selectedTab == TabAnalysis)
                analysisPanel.OnGUI();
            else
                bootConfigPanel.OnGUI();
        }
    }
}
