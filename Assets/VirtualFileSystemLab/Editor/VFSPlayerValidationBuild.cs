using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// 独立 Windows 真机验证 Player 一键构建器：
    /// 自动执行 SBP 打包 -> 同步随包资源到 StreamingAssets -> 打出 Builds/VFSValidation/VFSValidation.exe，
    /// 脱离 Unity Editor 环境完整验证真实脚本保留、自定义 Shader、离线覆盖与游戏内 VFSRuntimeMonitor。
    /// </summary>
    public static class VFSPlayerValidationBuild
    {
        private const string BootScenePath = "Assets/VirtualFileSystemLab/VFS_TestBoot.unity";

        [MenuItem("VFS/构建真机验证 Player", priority = 100)]
        public static void BuildWindowsValidationPlayer()
        {
            if (EditorApplication.isPlaying)
                throw new InvalidOperationException("请先退出 PlayMode 再构建真机验证 Player。");

            if (!File.Exists(Path.Combine(VFSEditorPaths.ProjectRootPath, BootScenePath)))
                throw new FileNotFoundException($"缺少真机验证启动场景: {BootScenePath}");

            // 1. 在临时隔离目录执行最新 SBP 构建并同步到 StreamingAssets 随包目录（避免污染开发者 VFSBuild 历史版本列表）
            string tempRepoDir = Path.Combine(Path.GetTempPath(), "NovaVFS_PlayerValidationRepo_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRepoDir);
            string prevOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            try
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = tempRepoDir;
                VFSDiskStore.LoadAll();
                VFSBuildReport vfsReport = VFSBuildPipeline.Build(
                    version: "player_validation",
                    buildTarget: BuildTarget.StandaloneWindows64,
                    allowOverwriteExistingVersion: true);
                if (!vfsReport.Succeeded || !vfsReport.UsedSbp)
                    throw new InvalidOperationException($"VFS SBP 打包失败: {vfsReport.Error}");

                VFSDeploymentUtility.CopyLatestBuildToBuildInDirectory();
            }
            finally
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = prevOverride;
                try
                {
                    if (Directory.Exists(tempRepoDir))
                        Directory.Delete(tempRepoDir, recursive: true);
                }
                catch
                {
                }
            }

            // 2. 确保 StreamingAssets/Nova/vfs_config.xml 存在（若尚未创建则临时生成默认 Standalone 配置，构建完成后还原）
            string bootConfigPath = VFSPaths.BootConfigFilePath;
            bool createdTempBootConfig = VFSBootConfigEditorUtility.EnsureDefaultBootConfigExists();

            // 3. 临时设置窗口化运行参数并构建独立 Windows .exe，结束后完整还原 PlayerSettings
            string outputDir = Path.Combine(VFSEditorPaths.ProjectRootPath, "Builds", "VFSValidation");
            Directory.CreateDirectory(outputDir);
            string exePath = Path.Combine(outputDir, "VFSValidation.exe");

            bool prevRunInBackground = PlayerSettings.runInBackground;
            bool prevResizable = PlayerSettings.resizableWindow;
            FullScreenMode prevFullscreen = PlayerSettings.fullScreenMode;

            try
            {
                PlayerSettings.runInBackground = true;
                PlayerSettings.resizableWindow = true;
                PlayerSettings.fullScreenMode = FullScreenMode.Windowed;

                BuildReport buildReport = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { BootScenePath },
                    locationPathName = exePath,
                    target = BuildTarget.StandaloneWindows64,
                    options = BuildOptions.None
                });

                File.WriteAllText(
                    Path.Combine(outputDir, "BuildResult.txt"),
                    $"Result: {buildReport.summary.result}\nErrors: {buildReport.summary.totalErrors}\nWarnings: {buildReport.summary.totalWarnings}\nSize: {VFSUtility.FormatBytes(buildReport.summary.totalSize)}\nDuration: {buildReport.summary.totalTime}\n",
                    new UTF8Encoding(false));

                if (buildReport.summary.result != BuildResult.Succeeded)
                    throw new InvalidOperationException($"Windows 真机验证 Player 构建失败: {buildReport.summary.result}");

                File.WriteAllText(
                    Path.Combine(outputDir, "运行说明.txt"),
                    "1. 双击 VFSValidation.exe 运行：自动执行全部真机公开 API 验收项，完成后保持窗口打开。\n" +
                    "2. 点击窗口顶部悬浮的 Nova VFS Monitor 标题条可随时展开/收起游戏内监控面板，查看真实 AB 包、引用计数与持久化缓存占用。\n" +
                    "3. 自动化 CLI 验收：运行 `VFSValidation.exe --vfs-quit`，跑完后自动写出 Reports/<时间戳>/Summary.txt 与 Report.json 并返回退出码 0（通过）或 1（失败）。\n" +
                    "4. 离线更新实测：将导出的离线补丁包复制到 VFSValidation.exe 同级 AssetFiles/ 目录后重启即可验证离线覆盖。\n",
                    new UTF8Encoding(true));

                Debug.Log($"[VFS 真机验证] Windows Player 构建完成: {exePath}");
                EditorUtility.RevealInFinder(exePath);
            }
            finally
            {
                PlayerSettings.runInBackground = prevRunInBackground;
                PlayerSettings.resizableWindow = prevResizable;
                PlayerSettings.fullScreenMode = prevFullscreen;

                if (createdTempBootConfig)
                {
                    try
                    {
                        if (File.Exists(bootConfigPath))
                            File.Delete(bootConfigPath);
                        if (File.Exists(bootConfigPath + ".meta"))
                            File.Delete(bootConfigPath + ".meta");
                        AssetDatabase.Refresh();
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
