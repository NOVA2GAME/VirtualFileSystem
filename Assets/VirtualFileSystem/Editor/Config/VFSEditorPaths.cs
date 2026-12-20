using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS Editor 阶段统一路径与目录常量契约：
    /// - 构建产物目录：VFSBuild/{Platform}/{AppVersion}/（与远端 HTTP 目录 100% 同构，整目录可直接上传）
    /// - SBP 中间缓存：VFSBuild/_BundleCache/{Platform}/（与上传产物隔离，也不触碰 Unity Library/ 内部锁）
    /// </summary>
    public static class VFSEditorPaths
    {
        // ==================== 编辑器配置目录（受 SVN 管理） ====================
        public const string ConfigDirectoryAssetPath = "Assets/VFS";
        public const string DefaultDiskName = "Default";
        /// <summary>SBP 自动生成的 link.xml 同步到 Assets/ 下的默认路径（供 IL2CPP Managed Code Stripping 读取）。</summary>
        public const string GeneratedLinkXmlAssetPath = "Assets/VFS/Generated/link.xml";

        // ==================== 构建输出目录常量 ====================
        public const string BuildOutputRootFolderName = "VFSBuild";
        public const string BundleCacheFolderName = "_BundleCache";

        // ==================== 平台映射 ====================
        public static VFSPlatform MapBuildTargetToPlatform(BuildTarget buildTarget)
        {
            switch (buildTarget)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                    return VFSPlatform.Windows;
                case BuildTarget.Android:
                    return VFSPlatform.Android;
                case BuildTarget.iOS:
                    return VFSPlatform.iOS;
                case BuildTarget.WebGL:
                    return VFSPlatform.WebGL;
                case BuildTarget.StandaloneOSX:
                    return VFSPlatform.macOS;
                case BuildTarget.StandaloneLinux64:
                    return VFSPlatform.Linux;
                default:
                    throw new NotSupportedException($"不支持的构建目标平台: {buildTarget}");
            }
        }

        // ==================== 当前应用版本（原样采用 PlayerSettings.bundleVersion） ====================
        public static string CurrentAppVersion => VFSVersion.NormalizeAppVersion(PlayerSettings.bundleVersion);

        // ==================== 项目与配置完整路径 ====================
        public static string ProjectRootPath =>
            Path.GetDirectoryName(Application.dataPath) ?? Application.dataPath;

        public static string ConfigDirectoryFullPath =>
            Path.Combine(ProjectRootPath, ConfigDirectoryAssetPath.Replace('/', Path.DirectorySeparatorChar));

        public static string GetDiskXmlAssetPath(string fileName) =>
            $"{ConfigDirectoryAssetPath}/{fileName}";

        public static string GetDiskXmlFullPath(string fileName) =>
            Path.Combine(ConfigDirectoryFullPath, fileName);

        public static string GeneratedLinkXmlFullPath =>
            Path.Combine(ProjectRootPath, GeneratedLinkXmlAssetPath.Replace('/', Path.DirectorySeparatorChar));

        // ==================== 构建产物完整路径（VFSBuild/{Platform}/{AppVersion}） ====================
        /// <summary>仅用于自动化测试重定向构建输出目录，避免污染开发者的手工构建仓库。</summary>
        public static string TestBuildOutputDirectoryOverride { get; set; }

        public static string GetBuildPlatformRootDirectory(VFSPlatform platform) =>
            !string.IsNullOrEmpty(TestBuildOutputDirectoryOverride)
                ? TestBuildOutputDirectoryOverride
                : Path.Combine(ProjectRootPath, BuildOutputRootFolderName, VFSPaths.GetPlatformFolderName(platform));

        public static string GetBuildOutputDirectory(VFSPlatform platform, string appVersion)
        {
            if (!string.IsNullOrEmpty(TestBuildOutputDirectoryOverride))
                return TestBuildOutputDirectoryOverride;

            string normalized = string.IsNullOrWhiteSpace(appVersion)
                ? CurrentAppVersion
                : VFSVersion.NormalizeAppVersion(appVersion);
            return Path.Combine(GetBuildPlatformRootDirectory(platform), normalized);
        }

        public static string GetBuildBundleCacheDirectory(VFSPlatform platform) =>
            !string.IsNullOrEmpty(TestBuildOutputDirectoryOverride)
                ? Path.Combine(TestBuildOutputDirectoryOverride, BundleCacheFolderName)
                : Path.Combine(ProjectRootPath, BuildOutputRootFolderName, BundleCacheFolderName, VFSPaths.GetPlatformFolderName(platform));

        public static string GetBuildLatestVersionFilePath(VFSPlatform platform, string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(platform, appVersion), VFSPaths.RemoteVersionFileName);

        public static string GetBuildManifestsRootDirectory(VFSPlatform platform, string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(platform, appVersion), VFSPaths.ManifestFolderName);

        public static string GetBuildManifestDirectory(VFSPlatform platform, string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestsRootDirectory(platform, appVersion), resVersion);

        public static string GetBuildManifestBinaryPath(VFSPlatform platform, string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(platform, appVersion, resVersion), VFSPaths.ManifestBinaryFileName);

        public static string GetBuildManifestHashPath(VFSPlatform platform, string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(platform, appVersion, resVersion), VFSPaths.ManifestHashFileName);

        public static string GetBuildManifestXmlReportPath(VFSPlatform platform, string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(platform, appVersion, resVersion), VFSPaths.ManifestXmlReportFileName);

        public static string GetBuildPackagesDirectory(VFSPlatform platform, string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(platform, appVersion), VFSPaths.PackagesFolderName);

        public static string GetBuildPackagePath(VFSPlatform platform, string appVersion, string packageFileName) =>
            Path.Combine(GetBuildPackagesDirectory(platform, appVersion), packageFileName);
    }
}
