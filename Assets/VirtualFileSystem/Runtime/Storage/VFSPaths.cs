using System.IO;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// VFS Runtime 阶段统一路径与文件名契约（Windows 桌面端基线）。
    /// 集中管理随包目录、持久化目录、远端相对路径及所有运行时文件名/扩展名常量。
    /// </summary>
    public static class VFSPaths
    {
        // ==================== 平台与目录名常量 ====================
        public static VFSPlatform CurrentPlatform
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                return VFSPlatform.Android;
#elif UNITY_IOS && !UNITY_EDITOR
                return VFSPlatform.iOS;
#elif UNITY_WEBGL && !UNITY_EDITOR
                return VFSPlatform.WebGL;
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
                return VFSPlatform.macOS;
#elif UNITY_STANDALONE_LINUX && !UNITY_EDITOR
                return VFSPlatform.Linux;
#else
                return VFSPlatform.Windows;
#endif
            }
        }

        public static string GetPlatformFolderName(VFSPlatform platform) => platform.ToString();
        public static string PlatformFolderName => GetPlatformFolderName(CurrentPlatform);
        public static string CurrentAppVersion => VFSVersion.NormalizeAppVersion(TestAppVersionOverride ?? Application.version);
        public const string RootFolderName = "Nova";
        public const string PersistentRootFolderName = "AssetFiles";
        public const string ManifestFolderName = "Manifest";
        public const string PackagesFolderName = "Packages";
        public const string DownloadsFolderName = "Downloads";

        // ==================== 文件名与扩展名常量 ====================
        public const string PackageFileExtension = ".pkg";
        public const string DownloadTempExtension = ".download";
        public const string AtomicWriteTempExtension = ".tmp";
        public const string ManifestBinaryFileName = "vfs_manifest.bin";
        public const string ManifestHashFileName = "vfs_manifest.hash";
        public const string ManifestXmlReportFileName = "vfs_manifest_report.xml";
        public const string VersionFileName = "version.txt";
        public const string RemoteVersionFileName = VersionFileName;
        public const string VerifiedCacheFileName = "verified_packages.txt";
        public const string BootConfigFileName = "vfs_config.xml";

        // 仅用于自动化测试隔离路径与应用版本，业务层不直接修改。
        internal static string TestBuildInRootOverride { get; set; }
        internal static string TestPersistentRootOverride { get; set; }
        internal static string TestAppVersionOverride { get; set; }
        internal static string TestBootConfigPathOverride { get; set; }

        // ==================== 启动配置文件（StreamingAssets/Nova/vfs_config.xml，与平台随包目录平级隔离） ====================
        public static string BootConfigFilePath
        {
            get
            {
                if (!string.IsNullOrEmpty(TestBootConfigPathOverride))
                    return TestBootConfigPathOverride;

                return Path.Combine(Application.streamingAssetsPath, RootFolderName, BootConfigFileName);
            }
        }

        // ==================== 随包目录（StreamingAssets/Nova/Windows） ====================
        public static string BuildInRootDirectory
        {
            get
            {
                if (!string.IsNullOrEmpty(TestBuildInRootOverride))
                    return TestBuildInRootOverride;

                return Path.Combine(Application.streamingAssetsPath, RootFolderName, PlatformFolderName);
            }
        }

        public static string BuildInVersionFilePath => Path.Combine(BuildInRootDirectory, VersionFileName);
        public static string BuildInManifestDirectory => Path.Combine(BuildInRootDirectory, ManifestFolderName);
        public static string GetBuildInManifestDirectory(string version) => Path.Combine(BuildInManifestDirectory, version);
        public static string GetBuildInManifestBinaryPath(string version) => Path.Combine(GetBuildInManifestDirectory(version), ManifestBinaryFileName);
        public static string GetBuildInManifestHashPath(string version) => Path.Combine(GetBuildInManifestDirectory(version), ManifestHashFileName);
        public static string BuildInPackagesDirectory => Path.Combine(BuildInRootDirectory, PackagesFolderName);

        // ==================== 持久化目录（<AppRoot>/AssetFiles） ====================
        public static string PersistentRootDirectory
        {
            get
            {
                if (!string.IsNullOrEmpty(TestPersistentRootOverride))
                    return TestPersistentRootOverride;

                string appParent = Path.GetDirectoryName(Application.dataPath) ?? Application.dataPath;
                return Path.Combine(appParent, PersistentRootFolderName);
            }
        }

        public static string PersistentVersionFilePath => Path.Combine(PersistentRootDirectory, VersionFileName);
        public static string PersistentManifestDirectory => Path.Combine(PersistentRootDirectory, ManifestFolderName);
        public static string GetPersistentManifestDirectory(string version) => Path.Combine(PersistentManifestDirectory, version);
        public static string GetPersistentManifestBinaryPath(string version) => Path.Combine(GetPersistentManifestDirectory(version), ManifestBinaryFileName);
        public static string GetPersistentManifestHashPath(string version) => Path.Combine(GetPersistentManifestDirectory(version), ManifestHashFileName);
        public static string PersistentVerifiedCachePath => Path.Combine(PersistentManifestDirectory, VerifiedCacheFileName);
        public static string PersistentPackagesDirectory => Path.Combine(PersistentRootDirectory, PackagesFolderName);
        public static string PersistentDownloadsDirectory => Path.Combine(PersistentRootDirectory, DownloadsFolderName);

        // ==================== 文件名与本地路径拼接 ====================
        public static string GetPackageFileName(string packageName, string hash) =>
            string.IsNullOrEmpty(hash)
                ? $"{packageName}{PackageFileExtension}"
                : $"{packageName}_{hash}{PackageFileExtension}";

        public static string GetBuildInPackagePath(string fileName) =>
            Path.Combine(BuildInPackagesDirectory, fileName);

        public static string GetPersistentPackagePath(string fileName) =>
            Path.Combine(PersistentPackagesDirectory, fileName);

        public static string GetTempDownloadPath(string fileName) =>
            Path.Combine(PersistentDownloadsDirectory, fileName + DownloadTempExtension);

        // ==================== 远端 HTTP 相对路径 ====================
        public static string GetRemoteAppRootRelativePath(VFSPlatform? platform = null, string appVersion = null) =>
            $"{GetPlatformFolderName(platform ?? CurrentPlatform)}/{(string.IsNullOrWhiteSpace(appVersion) ? CurrentAppVersion : appVersion.Trim())}";

        public static string GetRemoteVersionRelativePath() =>
            RemoteVersionFileName;

        public static string GetRemoteManifestHashRelativePath(VFSVersion version) =>
            $"{ManifestFolderName}/{version}/{ManifestHashFileName}";

        public static string GetRemoteManifestBinaryRelativePath(VFSVersion version) =>
            $"{ManifestFolderName}/{version}/{ManifestBinaryFileName}";

        public static string GetRemotePackageRelativePath(string packageFileName) =>
            $"{PackagesFolderName}/{packageFileName}";
    }
}
