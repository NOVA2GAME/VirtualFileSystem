using System;
using System.IO;
using Nova.VFS.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.EditMode
{
    /// <summary>
    /// PlayMode 运行时回归测试的构建前/后置钩子（在 EditMode 阶段执行）：
    /// 进入 PlayMode 前自动使用真实 SBP 管线将当前工程 TestVFS 资产打入隔离临时目录，
    /// 彻底杜绝 StreamingAssets 旧包引发的脚本缺失警告，且绝不覆写开发者的 VFSBuild/Windows。
    /// </summary>
    public sealed class VFSPlayModeBuildSetup : IPrebuildSetup, IPostBuildCleanup
    {
        public const string SessionBuildDirKey = "Nova.VFS.PlayModeFixtureBuildDir";

        public void Setup()
        {
            string tempRepoDir = Path.Combine(Path.GetTempPath(), "NovaVFS_PlayModeRepo_" + Guid.NewGuid().ToString("N"));
            string tempBuildInDir = Path.Combine(Path.GetTempPath(), "NovaVFS_PlayModeBuildIn_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRepoDir);
            Directory.CreateDirectory(tempBuildInDir);

            string previousOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            try
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = tempRepoDir;
                VFSDiskStore.LoadAll();
                VFSBuildReport report = VFSBuildPipeline.Build("1.0.0");
                if (!report.Succeeded)
                    throw new InvalidOperationException($"PlayMode 测试前置 SBP 构建失败: {report.Error}");
                if (!report.UsedSbp)
                    throw new InvalidOperationException("PlayMode 测试前置构建未走 SBP 管线。");

                // 经标准部署工具导出为统一目录结构（version.txt + Manifest/<ver>/ + Packages/*.pkg），供 PlayMode 运行时挂载
                VFSDeploymentUtility.ExportVersionPackage("1.0.0", tempBuildInDir, asZip: false);

                SessionState.SetString(SessionBuildDirKey, tempBuildInDir);
                Debug.Log($"[VFS TestSetup] PlayMode 隔离 SBP 测试包已就绪: {tempBuildInDir}");
            }
            catch
            {
                TryDeleteDirectory(tempBuildInDir);
                throw;
            }
            finally
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = previousOverride;
                TryDeleteDirectory(tempRepoDir);
            }
        }

        public void Cleanup()
        {
            string tempBuildDir = SessionState.GetString(SessionBuildDirKey, string.Empty);
            SessionState.EraseString(SessionBuildDirKey);
            if (!string.IsNullOrEmpty(tempBuildDir))
                TryDeleteDirectory(tempBuildDir);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
