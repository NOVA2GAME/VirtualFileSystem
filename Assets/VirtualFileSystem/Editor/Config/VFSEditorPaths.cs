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

        // ==================== 构建输出目录常量 ====================
        public const string BuildOutputRootFolderName = "VFSBuild";
        public const string BundleCacheFolderName = "_BundleCache";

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

        // ==================== 构建产物完整路径（VFSBuild/{Platform}/{AppVersion}） ====================
        /// <summary>仅用于自动化测试重定向构建输出目录，避免污染开发者的手工构建仓库。</summary>
        public static string TestBuildOutputDirectoryOverride { get; set; }

        public static string BuildPlatformRootDirectory =>
            !string.IsNullOrEmpty(TestBuildOutputDirectoryOverride)
                ? TestBuildOutputDirectoryOverride
                : Path.Combine(ProjectRootPath, BuildOutputRootFolderName, VFSPaths.PlatformFolderName);

        public static string GetBuildOutputDirectory(string appVersion)
        {
            if (!string.IsNullOrEmpty(TestBuildOutputDirectoryOverride))
                return TestBuildOutputDirectoryOverride;

            string normalized = string.IsNullOrWhiteSpace(appVersion)
                ? CurrentAppVersion
                : VFSVersion.NormalizeAppVersion(appVersion);
            return Path.Combine(BuildPlatformRootDirectory, normalized);
        }

        public static string BuildOutputDirectory => GetBuildOutputDirectory(CurrentAppVersion);

        public static string BuildBundleCacheDirectory =>
            !string.IsNullOrEmpty(TestBuildOutputDirectoryOverride)
                ? Path.Combine(TestBuildOutputDirectoryOverride, BundleCacheFolderName)
                : Path.Combine(ProjectRootPath, BuildOutputRootFolderName, BundleCacheFolderName, VFSPaths.PlatformFolderName);

        public static string GetBuildLatestVersionFilePath(string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(appVersion), VFSPaths.RemoteVersionFileName);

        public static string BuildLatestVersionFilePath => GetBuildLatestVersionFilePath(CurrentAppVersion);

        public static string GetBuildManifestsRootDirectory(string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(appVersion), VFSPaths.ManifestFolderName);

        public static string BuildManifestsRootDirectory => GetBuildManifestsRootDirectory(CurrentAppVersion);

        public static string GetBuildManifestDirectory(string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestsRootDirectory(appVersion), resVersion);

        public static string GetBuildManifestDirectory(string resVersion) =>
            GetBuildManifestDirectory(CurrentAppVersion, resVersion);

        public static string GetBuildManifestBinaryPath(string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(appVersion, resVersion), VFSPaths.ManifestBinaryFileName);

        public static string GetBuildManifestBinaryPath(string resVersion) =>
            GetBuildManifestBinaryPath(CurrentAppVersion, resVersion);

        public static string GetBuildManifestHashPath(string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(appVersion, resVersion), VFSPaths.ManifestHashFileName);

        public static string GetBuildManifestHashPath(string resVersion) =>
            GetBuildManifestHashPath(CurrentAppVersion, resVersion);

        public static string GetBuildManifestXmlReportPath(string appVersion, string resVersion) =>
            Path.Combine(GetBuildManifestDirectory(appVersion, resVersion), VFSPaths.ManifestXmlReportFileName);

        public static string GetBuildManifestXmlReportPath(string resVersion) =>
            GetBuildManifestXmlReportPath(CurrentAppVersion, resVersion);

        public static string GetBuildPackagesDirectory(string appVersion) =>
            Path.Combine(GetBuildOutputDirectory(appVersion), VFSPaths.PackagesFolderName);

        public static string BuildPackagesDirectory => GetBuildPackagesDirectory(CurrentAppVersion);

        public static string GetBuildPackagePath(string appVersion, string packageFileName) =>
            Path.Combine(GetBuildPackagesDirectory(appVersion), packageFileName);

        public static string GetBuildPackagePath(string packageFileName) =>
            GetBuildPackagePath(CurrentAppVersion, packageFileName);
    }
}
