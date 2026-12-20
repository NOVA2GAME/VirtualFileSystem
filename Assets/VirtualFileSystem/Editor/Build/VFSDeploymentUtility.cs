using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    public sealed class VFSBuiltVersionInfo
    {
        public string ResVersion { get; }
        public string AppVersion { get; }
        public long BuildTimestampUtc { get; }
        public string BuildTimeLocalText { get; }
        public int PackageCount { get; }
        public int AssetCount { get; }
        public ulong TotalBytes { get; }
        public bool IsLatest { get; }
        public string ManifestDirectory { get; }
        public string ManifestBinaryPath { get; }
        public string ManifestXmlReportPath => Path.Combine(ManifestDirectory, VFSPaths.ManifestXmlReportFileName);

        public VFSBuiltVersionInfo(
            string resVersion,
            string appVersion,
            long buildTimestampUtc,
            int packageCount,
            int assetCount,
            ulong totalBytes,
            bool isLatest,
            string manifestDirectory,
            string manifestBinaryPath)
        {
            ResVersion = resVersion;
            AppVersion = appVersion;
            BuildTimestampUtc = buildTimestampUtc;
            BuildTimeLocalText = DateTimeOffset.FromUnixTimeSeconds(buildTimestampUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            PackageCount = packageCount;
            AssetCount = assetCount;
            TotalBytes = totalBytes;
            IsLatest = isLatest;
            ManifestDirectory = manifestDirectory;
            ManifestBinaryPath = manifestBinaryPath;
        }
    }

    public readonly struct OfflinePatchExportResult
    {
        public string ExportPath { get; }
        public string TargetVersion { get; }
        public string BaselineVersion { get; }
        public bool IsZip { get; }
        public int ExportedPackageCount { get; }
        public int SkippedUnchangedCount { get; }
        public ulong ExportedBytes { get; }

        public OfflinePatchExportResult(
            string exportPath,
            string targetVersion,
            string baselineVersion,
            bool isZip,
            int exportedPackageCount,
            int skippedUnchangedCount,
            ulong exportedBytes)
        {
            ExportPath = exportPath;
            TargetVersion = targetVersion ?? string.Empty;
            BaselineVersion = baselineVersion ?? string.Empty;
            IsZip = isZip;
            ExportedPackageCount = exportedPackageCount;
            SkippedUnchangedCount = skippedUnchangedCount;
            ExportedBytes = exportedBytes;
        }
    }

    public readonly struct IncrementalDiffPreview
    {
        public bool IsValid { get; }
        public string BaselineVersion { get; }
        public string TargetVersion { get; }
        public int ChangedPackageCount { get; }
        public int SkippedPackageCount { get; }
        public ulong ChangedBytes { get; }

        public IncrementalDiffPreview(
            bool isValid,
            string baselineVersion,
            string targetVersion,
            int changedPackageCount,
            int skippedPackageCount,
            ulong changedBytes)
        {
            IsValid = isValid;
            BaselineVersion = baselineVersion ?? string.Empty;
            TargetVersion = targetVersion ?? string.Empty;
            ChangedPackageCount = changedPackageCount;
            SkippedPackageCount = skippedPackageCount;
            ChangedBytes = changedBytes;
        }
    }

    public readonly struct OrphanCleanupResult
    {
        public int DeletedPackageCount { get; }
        public ulong FreedBytes { get; }
        public bool SkippedDueToUnreadableManifests { get; }
        public string Warning { get; }

        public OrphanCleanupResult(int deletedPackageCount, ulong freedBytes)
            : this(deletedPackageCount, freedBytes, skippedDueToUnreadableManifests: false, warning: string.Empty)
        {
        }

        public OrphanCleanupResult(
            int deletedPackageCount,
            ulong freedBytes,
            bool skippedDueToUnreadableManifests,
            string warning)
        {
            DeletedPackageCount = deletedPackageCount;
            FreedBytes = freedBytes;
            SkippedDueToUnreadableManifests = skippedDueToUnreadableManifests;
            Warning = warning ?? string.Empty;
        }
    }

    public enum VFSBuildInState
    {
        Empty = 0,
        Complete = 1,
        Partial = 2,
        Invalid = 3
    }

    public readonly struct VFSBuildInStatus
    {
        public VFSBuildInState State { get; }
        public string AppVersion { get; }
        public string ResVersion { get; }
        public int PresentPackageCount { get; }
        public int TotalPackageCount { get; }
        public ulong PresentBytes { get; }
        public string Detail { get; }

        public bool HasAnyFiles => State != VFSBuildInState.Empty;

        public VFSBuildInStatus(
            VFSBuildInState state,
            string appVersion,
            string resVersion,
            int presentPackageCount,
            int totalPackageCount,
            ulong presentBytes,
            string detail)
        {
            State = state;
            AppVersion = appVersion ?? string.Empty;
            ResVersion = resVersion ?? string.Empty;
            PresentPackageCount = presentPackageCount;
            TotalPackageCount = totalPackageCount;
            PresentBytes = presentBytes;
            Detail = detail ?? string.Empty;
        }
    }

    /// <summary>
    /// VFS 历史版本归档与构建产物部署工具（与构建管线解耦）：
    /// 1. 跨全应用版本扫描 VFSBuild/{Platform}/* 列出全部历史构建版本；
    /// 2. 支持指定任意版本覆盖至 StreamingAssets 随包目录，并检视/清空当前随包目录状态；
    /// 3. 支持按指定版本全量导出（统一结构，离线与远端 HTTP 通用，文件夹或 .zip）；
    /// 4. 支持同应用版本下任选「基准 → 目标」差量导出（文件夹或 .zip）；
    /// 5. 删除指定历史版本时自动联动清理零引用的孤儿 .pkg 与空目录。
    /// </summary>
    public static class VFSDeploymentUtility
    {
        public static string GetLatestBuiltVersion() =>
            GetLatestBuiltVersion(VFSEditorPaths.CurrentAppVersion);

        public static string GetLatestBuiltVersion(string appVersion)
        {
            string verFile = VFSEditorPaths.GetBuildLatestVersionFilePath(VFSPaths.CurrentPlatform, appVersion);
            if (File.Exists(verFile))
            {
                string text = File.ReadAllText(verFile, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(text) && File.Exists(VFSEditorPaths.GetBuildManifestBinaryPath(VFSPaths.CurrentPlatform, appVersion, text)))
                    return text;
            }

            List<VFSBuiltVersionInfo> versions = ListBuiltVersions(appVersion);
            return versions.Count > 0 ? versions[0].ResVersion : string.Empty;
        }

        public static List<VFSBuiltVersionInfo> ListBuiltVersions() =>
            ListBuiltVersions(VFSEditorPaths.CurrentAppVersion);

        public static List<VFSBuiltVersionInfo> ListBuiltVersions(string appVersion)
        {
            var list = new List<VFSBuiltVersionInfo>();
            CollectBuiltVersionsInAppDirectory(VFSEditorPaths.GetBuildOutputDirectory(VFSPaths.CurrentPlatform, appVersion), list);
            SortBuiltVersions(list);
            return list;
        }

        /// <summary>
        /// 扫描当前平台目录下全部应用版本（VFSBuild/{Platform}/*）的全部历史构建版本，按构建时间倒序排列。
        /// </summary>
        public static List<VFSBuiltVersionInfo> ListAllBuiltVersions()
        {
            if (!string.IsNullOrEmpty(VFSEditorPaths.TestBuildOutputDirectoryOverride))
                return ListBuiltVersions();

            var list = new List<VFSBuiltVersionInfo>();
            string platformRoot = VFSEditorPaths.GetBuildPlatformRootDirectory(VFSPaths.CurrentPlatform);
            if (!Directory.Exists(platformRoot))
                return list;

            string[] appDirs = Directory.GetDirectories(platformRoot);
            for (int i = 0; i < appDirs.Length; i++)
            {
                string folderName = Path.GetFileName(appDirs[i]);
                if (string.Equals(folderName, VFSEditorPaths.BundleCacheFolderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                CollectBuiltVersionsInAppDirectory(appDirs[i], list);
            }

            SortBuiltVersions(list);
            return list;
        }

        private static void CollectBuiltVersionsInAppDirectory(string appOutputDir, List<VFSBuiltVersionInfo> target)
        {
            string manifestsRoot = Path.Combine(appOutputDir, VFSPaths.ManifestFolderName);
            if (!Directory.Exists(manifestsRoot))
                return;

            string verFilePath = Path.Combine(appOutputDir, VFSPaths.RemoteVersionFileName);
            string latestFromFile = File.Exists(verFilePath)
                ? File.ReadAllText(verFilePath, Encoding.UTF8).Trim()
                : string.Empty;

            string[] dirs = Directory.GetDirectories(manifestsRoot);
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                string folderVer = Path.GetFileName(dir);
                string binPath = Path.Combine(dir, VFSPaths.ManifestBinaryFileName);
                if (!File.Exists(binPath))
                    continue;

                try
                {
                    VFSManifest manifest = VFSManifest.FromBinary(File.ReadAllBytes(binPath));
                    string xmlReportPath = Path.Combine(dir, VFSPaths.ManifestXmlReportFileName);
                    long buildTimestampUtc = ResolveBuiltTimestampUtc(xmlReportPath, binPath);
                    target.Add(new VFSBuiltVersionInfo(
                        manifest.Version,
                        manifest.AppVersion,
                        buildTimestampUtc,
                        manifest.Packages.Count,
                        manifest.Assets.Count,
                        manifest.ComputeTotalPackageSize(),
                        string.Equals(manifest.Version, latestFromFile, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(folderVer, latestFromFile, StringComparison.OrdinalIgnoreCase),
                        dir,
                        binPath));
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[VFS] 跳过无法解析的历史清单 '{binPath}': {ex.Message}");
                }
            }
        }

        private static long ResolveBuiltTimestampUtc(string xmlReportPath, string binPath)
        {
            // 优先从可读 XML 报告头部的 BuildTime="yyyyMMdd-HHmmss" 解析；缺失或解析失败直接兜底取 .bin 文件修改时间
            if (!string.IsNullOrEmpty(xmlReportPath) && File.Exists(xmlReportPath))
            {
                try
                {
                    using (var sr = new StreamReader(xmlReportPath, Encoding.UTF8))
                    using (var reader = XmlReader.Create(sr))
                    {
                        while (reader.Read())
                        {
                            if (reader.NodeType != XmlNodeType.Element)
                                continue;

                            string buildTimeText = reader.GetAttribute("BuildTime");
                            if (!string.IsNullOrEmpty(buildTimeText) &&
                                DateTime.TryParseExact(
                                    buildTimeText.Trim(),
                                    "yyyyMMdd-HHmmss",
                                    CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeLocal,
                                    out DateTime localDt))
                            {
                                return new DateTimeOffset(localDt).ToUnixTimeSeconds();
                            }
                            break;
                        }
                    }
                }
                catch
                {
                }
            }

            try
            {
                if (!string.IsNullOrEmpty(binPath) && File.Exists(binPath))
                    return new DateTimeOffset(File.GetLastWriteTimeUtc(binPath), TimeSpan.Zero).ToUnixTimeSeconds();
            }
            catch
            {
            }

            return 0L;
        }

        private static void SortBuiltVersions(List<VFSBuiltVersionInfo> list)
        {
            list.Sort((a, b) =>
            {
                int cmp = b.BuildTimestampUtc.CompareTo(a.BuildTimestampUtc);
                if (cmp != 0)
                    return cmp;
                cmp = string.Compare(b.AppVersion, a.AppVersion, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(b.ResVersion, a.ResVersion, StringComparison.OrdinalIgnoreCase);
            });
        }

        public static bool TryLoadBuiltManifest(string resVersion, out VFSManifest manifest, out byte[] binaryBytes, out string hashText) =>
            TryLoadBuiltManifest(VFSEditorPaths.CurrentAppVersion, resVersion, out manifest, out binaryBytes, out hashText);

        public static bool TryLoadBuiltManifest(string appVersion, string resVersion, out VFSManifest manifest, out byte[] binaryBytes, out string hashText)
        {
            manifest = null;
            binaryBytes = null;
            hashText = null;

            if (string.IsNullOrWhiteSpace(resVersion))
                return false;

            string ver = resVersion.Trim();
            string binPath = VFSEditorPaths.GetBuildManifestBinaryPath(VFSPaths.CurrentPlatform, appVersion, ver);
            string hashPath = VFSEditorPaths.GetBuildManifestHashPath(VFSPaths.CurrentPlatform, appVersion, ver);
            if (!File.Exists(binPath) || !File.Exists(hashPath))
                return false;

            binaryBytes = File.ReadAllBytes(binPath);
            hashText = File.ReadAllText(hashPath, Encoding.UTF8).Trim();
            manifest = VFSManifest.FromBinary(binaryBytes);
            return true;
        }

        public static bool TryLoadLatestBuiltManifest(out VFSManifest manifest, out byte[] binaryBytes, out string hashText)
        {
            string latest = GetLatestBuiltVersion();
            return TryLoadBuiltManifest(latest, out manifest, out binaryBytes, out hashText);
        }

        public static OfflinePatchExportResult CopyLatestBuildToBuildInDirectory() =>
            CopyVersionToBuildInDirectory(VFSEditorPaths.CurrentAppVersion, resVersion: null);

        public static OfflinePatchExportResult CopyVersionToBuildInDirectory(string resVersion) =>
            CopyVersionToBuildInDirectory(VFSEditorPaths.CurrentAppVersion, resVersion);

        public static OfflinePatchExportResult CopyVersionToBuildInDirectory(string appVersion, string resVersion)
        {
            string targetApp = string.IsNullOrWhiteSpace(appVersion) ? VFSEditorPaths.CurrentAppVersion : appVersion.Trim();
            string targetVer = string.IsNullOrWhiteSpace(resVersion) ? GetLatestBuiltVersion(targetApp) : resVersion.Trim();
            if (!TryLoadBuiltManifest(targetApp, targetVer, out VFSManifest manifest, out _, out _))
                throw new FileNotFoundException($"未找到构建版本 '{targetApp}/{targetVer}' 的清单产物，请先执行 VFS 构建。");

            string targetRoot = VFSPaths.BuildInRootDirectory;
            OfflinePatchExportResult result = ExportToDirectoryInternal(
                targetApp,
                manifest,
                baselineManifest: null,
                targetRoot,
                cleanTargetFirst: true,
                includeXmlReport: false);

            AssetDatabase.Refresh();
            Debug.Log($"[VFS] 已覆盖版本 {manifest.Version}（应用版本 {manifest.AppVersion}）到随包目录 {targetRoot}（{result.ExportedPackageCount} 个包，{VFSUtility.FormatBytes(result.ExportedBytes)}）");
            return result;
        }

        /// <summary>
        /// 导出指定版本的纯净完整资源包（统一结构：version.txt + Manifest/&lt;ResVersion&gt;/ + Packages/，离线与远端 HTTP 通用），支持文件夹或 .zip 压缩包。
        /// </summary>
        public static OfflinePatchExportResult ExportVersionPackage(
            string resVersion,
            string destinationPath,
            bool asZip = false) =>
            ExportVersionPackage(VFSEditorPaths.CurrentAppVersion, resVersion, destinationPath, asZip);

        public static OfflinePatchExportResult ExportVersionPackage(
            string appVersion,
            string resVersion,
            string destinationPath,
            bool asZip = false)
        {
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("导出路径不能为空。", nameof(destinationPath));

            string targetApp = string.IsNullOrWhiteSpace(appVersion) ? VFSEditorPaths.CurrentAppVersion : appVersion.Trim();
            string targetVer = string.IsNullOrWhiteSpace(resVersion) ? GetLatestBuiltVersion(targetApp) : resVersion.Trim();
            if (!TryLoadBuiltManifest(targetApp, targetVer, out VFSManifest manifest, out _, out _))
                throw new FileNotFoundException($"未找到构建版本 '{targetApp}/{targetVer}' 的清单产物。");

            return ExportWithOptionalZip(targetApp, manifest, baselineManifest: null, destinationPath, asZip);
        }

        /// <summary>
        /// 检视当前 StreamingAssets 随包目录（StreamingAssets/Nova/{Platform}/）的资源版本与包完整度（空 / 完整 / 部分随包 / 损坏）。
        /// </summary>
        public static VFSBuildInStatus InspectBuildInDirectory()
        {
            string root = VFSPaths.BuildInRootDirectory;
            if (!Directory.Exists(root))
                return new VFSBuildInStatus(VFSBuildInState.Empty, null, null, 0, 0, 0UL, "目录不存在");

            bool hasRealFiles = false;
            try
            {
                string[] allFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
                for (int i = 0; i < allFiles.Length; i++)
                {
                    if (!allFiles[i].EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRealFiles = true;
                        break;
                    }
                }
            }
            catch
            {
            }

            if (!hasRealFiles)
                return new VFSBuildInStatus(VFSBuildInState.Empty, null, null, 0, 0, 0UL, "目录为空");

            string verFile = VFSPaths.BuildInVersionFilePath;
            if (!File.Exists(verFile))
                return new VFSBuildInStatus(VFSBuildInState.Invalid, null, null, 0, 0, 0UL, "存在残留文件但缺少 version.txt");

            string verText = File.ReadAllText(verFile, Encoding.UTF8).Trim().TrimStart('\uFEFF');
            if (!VFSVersion.TryParse(verText, out VFSVersion parsedVer))
                return new VFSBuildInStatus(VFSBuildInState.Invalid, null, verText, 0, 0, 0UL, $"version.txt 内容无效: '{verText}'");

            string binPath = VFSPaths.GetBuildInManifestBinaryPath(parsedVer.Value);
            if (!File.Exists(binPath))
                return new VFSBuildInStatus(VFSBuildInState.Invalid, null, parsedVer.Value, 0, 0, 0UL, $"缺少清单文件 Manifest/{parsedVer.Value}/vfs_manifest.bin");

            try
            {
                VFSManifest manifest = VFSManifest.FromBinary(File.ReadAllBytes(binPath));
                int presentCount = 0;
                ulong presentBytes = 0UL;
                for (int i = 0; i < manifest.Packages.Count; i++)
                {
                    VFSPackageInfo pkg = manifest.Packages[i];
                    string pkgPath = VFSPaths.GetBuildInPackagePath(pkg.FileName);
                    if (File.Exists(pkgPath) && (ulong)new FileInfo(pkgPath).Length == pkg.Size)
                    {
                        presentCount++;
                        presentBytes += pkg.Size;
                    }
                }

                VFSBuildInState state = presentCount == manifest.Packages.Count
                    ? VFSBuildInState.Complete
                    : VFSBuildInState.Partial;
                return new VFSBuildInStatus(
                    state,
                    manifest.AppVersion,
                    manifest.Version,
                    presentCount,
                    manifest.Packages.Count,
                    presentBytes,
                    string.Empty);
            }
            catch (Exception ex)
            {
                return new VFSBuildInStatus(VFSBuildInState.Invalid, null, parsedVer.Value, 0, 0, 0UL, $"清单解析失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 清空当前平台的 StreamingAssets 随包目录（StreamingAssets/Nova/{Platform}/）。
        /// </summary>
        public static void ClearBuildInDirectory()
        {
            string root = VFSPaths.BuildInRootDirectory;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

            string metaPath = root + ".meta";
            if (File.Exists(metaPath))
                File.Delete(metaPath);

            AssetDatabase.Refresh();
            Debug.Log($"[VFS] 已清空随包目录: {root}");
        }

        /// <summary>
        /// 对比本机仓库中两个历史版本（baselineResVersion -> targetResVersion）导出差量补丁（统一结构，支持文件夹或 .zip）。
        /// </summary>
        public static OfflinePatchExportResult ExportIncrementalPatch(
            string baselineResVersion,
            string targetResVersion,
            string destinationPath,
            bool asZip = false) =>
            ExportIncrementalPatch(VFSEditorPaths.CurrentAppVersion, baselineResVersion, targetResVersion, destinationPath, asZip);

        public static OfflinePatchExportResult ExportIncrementalPatch(
            string appVersion,
            string baselineResVersion,
            string targetResVersion,
            string destinationPath,
            bool asZip = false)
        {
            if (string.IsNullOrWhiteSpace(baselineResVersion))
                throw new ArgumentException("基准版本号不能为空。", nameof(baselineResVersion));
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("导出路径不能为空。", nameof(destinationPath));

            string targetApp = string.IsNullOrWhiteSpace(appVersion) ? VFSEditorPaths.CurrentAppVersion : appVersion.Trim();
            string baselinePath = VFSEditorPaths.GetBuildManifestBinaryPath(VFSPaths.CurrentPlatform, targetApp, baselineResVersion.Trim());
            if (!File.Exists(baselinePath))
                throw new FileNotFoundException($"历史基准版本清单不存在: {baselinePath}");

            string targetVer = string.IsNullOrWhiteSpace(targetResVersion) ? GetLatestBuiltVersion(targetApp) : targetResVersion.Trim();
            if (!TryLoadBuiltManifest(targetApp, targetVer, out VFSManifest currentManifest, out _, out _))
                throw new FileNotFoundException($"目标版本 '{targetApp}/{targetVer}' 的清单产物不存在。");

            VFSManifest baseline = VFSManifest.FromBinary(File.ReadAllBytes(baselinePath));
            return ExportWithOptionalZip(targetApp, currentManifest, baseline, destinationPath, asZip);
        }

        /// <summary>
        /// 删除指定历史版本清单目录，若其为当前 version.txt 指向的最新版本则自动回退到剩余最新历史版本。
        /// </summary>
        public static bool DeleteBuiltVersion(string resVersion) =>
            DeleteBuiltVersion(VFSEditorPaths.CurrentAppVersion, resVersion);

        /// <summary>
        /// 只读预估：若删除指定版本，该应用版本 Packages/ 池中将被一并清理的孤儿 .pkg 数量与释放字节数。
        /// </summary>
        public static OrphanCleanupResult PreviewDeleteVersionOrphans(string appVersion, string resVersion)
        {
            if (string.IsNullOrWhiteSpace(resVersion))
                return new OrphanCleanupResult(0, 0UL);

            string targetApp = string.IsNullOrWhiteSpace(appVersion) ? VFSEditorPaths.CurrentAppVersion : appVersion.Trim();
            string appOutputDir = VFSEditorPaths.GetBuildOutputDirectory(VFSPaths.CurrentPlatform, targetApp);
            return ScanOrphanPackagesInAppDirectory(appOutputDir, deleteFiles: false, excludeResVersion: resVersion.Trim());
        }

        public static bool DeleteBuiltVersion(string resVersion, out OrphanCleanupResult cleanedOrphans) =>
            DeleteBuiltVersion(VFSEditorPaths.CurrentAppVersion, resVersion, out cleanedOrphans);

        public static bool DeleteBuiltVersion(string appVersion, string resVersion) =>
            DeleteBuiltVersion(appVersion, resVersion, out _);

        public static bool DeleteBuiltVersion(string appVersion, string resVersion, out OrphanCleanupResult cleanedOrphans)
        {
            cleanedOrphans = new OrphanCleanupResult(0, 0UL);
            if (string.IsNullOrWhiteSpace(resVersion))
                return false;

            string targetApp = string.IsNullOrWhiteSpace(appVersion) ? VFSEditorPaths.CurrentAppVersion : appVersion.Trim();
            string trimmedVer = resVersion.Trim();
            string dir = VFSEditorPaths.GetBuildManifestDirectory(VFSPaths.CurrentPlatform, targetApp, trimmedVer);
            if (!Directory.Exists(dir))
                return false;

            Directory.Delete(dir, recursive: true);

            List<VFSBuiltVersionInfo> remaining = ListBuiltVersions(targetApp);
            string verFile = VFSEditorPaths.GetBuildLatestVersionFilePath(VFSPaths.CurrentPlatform, targetApp);
            if (File.Exists(verFile))
            {
                string currentLatest = File.ReadAllText(verFile, Encoding.UTF8).Trim();
                if (string.Equals(currentLatest, trimmedVer, StringComparison.OrdinalIgnoreCase))
                {
                    if (remaining.Count > 0)
                        File.WriteAllText(verFile, remaining[0].ResVersion, new UTF8Encoding(false));
                    else
                        File.Delete(verFile);
                }
            }

            // 自动清理该应用版本下不再被任何剩余历史版本引用的孤儿 .pkg（采用 Fail-Closed 策略：任一剩余清单不可读即中止物理删包）
            string appOutputDir = VFSEditorPaths.GetBuildOutputDirectory(VFSPaths.CurrentPlatform, targetApp);
            cleanedOrphans = ScanOrphanPackagesInAppDirectory(appOutputDir, deleteFiles: true);

            // 若该应用版本下已无任何历史版本且未出现不可读清单，自动回收空应用版本目录（测试重定向目录不删根）
            if (remaining.Count == 0 &&
                !cleanedOrphans.SkippedDueToUnreadableManifests &&
                string.IsNullOrEmpty(VFSEditorPaths.TestBuildOutputDirectoryOverride))
            {
                TryDeleteEmptyAppOutputDirectory(appOutputDir);
            }

            return true;
        }

        /// <summary>
        /// 预览两个历史版本之间的增量变更明细（不写盘，供 UI 导出前实时显示变更包数、体积与跳过数）。
        /// </summary>
        public static IncrementalDiffPreview PreviewIncrementalDiff(string baselineResVersion, string targetResVersion) =>
            PreviewIncrementalDiff(VFSEditorPaths.CurrentAppVersion, baselineResVersion, targetResVersion);

        public static IncrementalDiffPreview PreviewIncrementalDiff(string appVersion, string baselineResVersion, string targetResVersion)
        {
            if (!TryLoadBuiltManifest(appVersion, baselineResVersion, out VFSManifest baseline, out _, out _) ||
                !TryLoadBuiltManifest(appVersion, targetResVersion, out VFSManifest target, out _, out _))
            {
                return default;
            }

            List<VFSPackageInfo> changed = DiffChangedPackages(target, baseline);
            ulong changedBytes = 0UL;
            for (int i = 0; i < changed.Count; i++)
                changedBytes += changed[i].Size;

            int skipped = target.Packages.Count - changed.Count;
            return new IncrementalDiffPreview(true, baseline.Version, target.Version, changed.Count, skipped, changedBytes);
        }

        private static OrphanCleanupResult ScanOrphanPackagesInAppDirectory(
            string appOutputDir,
            bool deleteFiles,
            string excludeResVersion = null)
        {
            string packagesDir = Path.Combine(appOutputDir, VFSPaths.PackagesFolderName);
            if (!Directory.Exists(packagesDir))
                return new OrphanCleanupResult(0, 0UL);

            // Fail-Closed 策略：孤儿回收严禁复用容错跳过版的历史列表扫描。
            // 只要 Manifest/ 下存在任意非待删子目录缺失 vfs_manifest.bin 或读取/解析失败，立刻中止孤儿 .pkg 删除，防止误删其他版本独占或共享包。
            var referencedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string manifestsRoot = Path.Combine(appOutputDir, VFSPaths.ManifestFolderName);
            if (Directory.Exists(manifestsRoot))
            {
                string[] dirs;
                try
                {
                    dirs = Directory.GetDirectories(manifestsRoot);
                }
                catch (Exception ex)
                {
                    string reason = $"无法枚举历史清单目录 '{manifestsRoot}'，已中止孤儿 .pkg 回收以防误删: {ex.Message}";
                    LogOrphanScanAborted(reason, deleteFiles);
                    return new OrphanCleanupResult(0, 0UL, skippedDueToUnreadableManifests: true, warning: reason);
                }

                for (int i = 0; i < dirs.Length; i++)
                {
                    string dir = dirs[i];
                    string folderVer = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(excludeResVersion) &&
                        string.Equals(folderVer, excludeResVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string binPath = Path.Combine(dir, VFSPaths.ManifestBinaryFileName);
                    if (!File.Exists(binPath))
                    {
                        string reason = $"历史版本目录 '{folderVer}' 缺少 {VFSPaths.ManifestBinaryFileName}，已中止孤儿 .pkg 回收以防误删其他版本资源包。";
                        LogOrphanScanAborted(reason, deleteFiles);
                        return new OrphanCleanupResult(0, 0UL, skippedDueToUnreadableManifests: true, warning: reason);
                    }

                    VFSManifest manifest;
                    try
                    {
                        manifest = VFSManifest.FromBinary(File.ReadAllBytes(binPath));
                    }
                    catch (Exception ex)
                    {
                        string reason = $"无法读取或解析历史清单 '{binPath}'（{ex.Message}），已中止孤儿 .pkg 回收以防误删其他版本资源包。";
                        LogOrphanScanAborted(reason, deleteFiles);
                        return new OrphanCleanupResult(0, 0UL, skippedDueToUnreadableManifests: true, warning: reason);
                    }

                    if (!string.IsNullOrEmpty(excludeResVersion) &&
                        string.Equals(manifest.Version, excludeResVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    for (int p = 0; p < manifest.Packages.Count; p++)
                        referencedFiles.Add(manifest.Packages[p].FileName);
                }
            }

            int orphanCount = 0;
            ulong orphanBytes = 0UL;
            string[] files = Directory.GetFiles(packagesDir);
            for (int i = 0; i < files.Length; i++)
            {
                string fileName = Path.GetFileName(files[i]);
                if (referencedFiles.Contains(fileName))
                    continue;

                ulong len = (ulong)new FileInfo(files[i]).Length;
                if (deleteFiles)
                    File.Delete(files[i]);
                orphanCount++;
                orphanBytes += len;
            }

            return new OrphanCleanupResult(orphanCount, orphanBytes);
        }

        private static void LogOrphanScanAborted(string reason, bool deleteFiles)
        {
            if (deleteFiles)
                Debug.LogError($"[VFS] {reason}");
            else
                Debug.LogWarning($"[VFS] {reason}");
        }

        private static void TryDeleteEmptyAppOutputDirectory(string appOutputDir)
        {
            try
            {
                if (!Directory.Exists(appOutputDir))
                    return;

                string manifestsDir = Path.Combine(appOutputDir, VFSPaths.ManifestFolderName);
                if (Directory.Exists(manifestsDir) && Directory.GetFileSystemEntries(manifestsDir).Length == 0)
                    Directory.Delete(manifestsDir, recursive: false);

                string packagesDir = Path.Combine(appOutputDir, VFSPaths.PackagesFolderName);
                if (Directory.Exists(packagesDir) && Directory.GetFileSystemEntries(packagesDir).Length == 0)
                    Directory.Delete(packagesDir, recursive: false);

                if (Directory.GetFileSystemEntries(appOutputDir).Length == 0)
                    Directory.Delete(appOutputDir, recursive: false);
            }
            catch
            {
            }
        }

        public static List<VFSPackageInfo> DiffChangedPackages(VFSManifest current, VFSManifest baseline)
        {
            var changed = new List<VFSPackageInfo>();
            if (current == null)
                return changed;

            var baselineFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (baseline != null)
            {
                for (int i = 0; i < baseline.Packages.Count; i++)
                    baselineFiles.Add(baseline.Packages[i].FileName);
            }

            for (int i = 0; i < current.Packages.Count; i++)
            {
                VFSPackageInfo pkg = current.Packages[i];
                if (!baselineFiles.Contains(pkg.FileName))
                    changed.Add(pkg);
            }

            return changed;
        }

        private static OfflinePatchExportResult ExportWithOptionalZip(
            string appVersion,
            VFSManifest currentManifest,
            VFSManifest baselineManifest,
            string destinationPath,
            bool asZip)
        {
            if (!asZip)
            {
                OfflinePatchExportResult dirResult = ExportToDirectoryInternal(
                    appVersion,
                    currentManifest,
                    baselineManifest,
                    destinationPath,
                    cleanTargetFirst: false,
                    includeXmlReport: true);
                LogExportSummary(dirResult);
                return dirResult;
            }

            string zipPath = destinationPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? destinationPath
                : destinationPath + ".zip";
            string parentDir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            string stageDir = Path.Combine(Path.GetTempPath(), "NovaVFS_ZipStage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);
            try
            {
                OfflinePatchExportResult staged = ExportToDirectoryInternal(
                    appVersion,
                    currentManifest,
                    baselineManifest,
                    stageDir,
                    cleanTargetFirst: false,
                    includeXmlReport: true);

                if (File.Exists(zipPath))
                    File.Delete(zipPath);

                ZipFile.CreateFromDirectory(stageDir, zipPath, System.IO.Compression.CompressionLevel.Optimal, includeBaseDirectory: false);

                var zipResult = new OfflinePatchExportResult(
                    zipPath,
                    staged.TargetVersion,
                    staged.BaselineVersion,
                    isZip: true,
                    staged.ExportedPackageCount,
                    staged.SkippedUnchangedCount,
                    staged.ExportedBytes);
                LogExportSummary(zipResult);
                return zipResult;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stageDir))
                        Directory.Delete(stageDir, recursive: true);
                }
                catch
                {
                }
            }
        }

        private static OfflinePatchExportResult ExportToDirectoryInternal(
            string appVersion,
            VFSManifest currentManifest,
            VFSManifest baselineManifest,
            string targetRoot,
            bool cleanTargetFirst,
            bool includeXmlReport)
        {
            if (cleanTargetFirst && Directory.Exists(targetRoot))
                Directory.Delete(targetRoot, recursive: true);

            string ver = currentManifest.Version;
            string srcBin = VFSEditorPaths.GetBuildManifestBinaryPath(VFSPaths.CurrentPlatform, appVersion, ver);
            string srcHash = VFSEditorPaths.GetBuildManifestHashPath(VFSPaths.CurrentPlatform, appVersion, ver);
            string srcXml = VFSEditorPaths.GetBuildManifestXmlReportPath(VFSPaths.CurrentPlatform, appVersion, ver);

            if (!File.Exists(srcBin) || !File.Exists(srcHash))
                throw new FileNotFoundException($"构建仓库缺少版本 '{appVersion}/{ver}' 的清单文件: {srcBin}");

            // 统一标准结构：version.txt + Manifest/<ResVersion>/ + Packages/（随包 / 离线持久化 / 远端 HTTP 全链路一致）
            string dstManifestDir = Path.Combine(targetRoot, VFSPaths.ManifestFolderName, ver);
            string dstPackagesDir = Path.Combine(targetRoot, VFSPaths.PackagesFolderName);

            Directory.CreateDirectory(dstManifestDir);
            Directory.CreateDirectory(dstPackagesDir);

            File.Copy(srcBin, Path.Combine(dstManifestDir, VFSPaths.ManifestBinaryFileName), overwrite: true);
            File.Copy(srcHash, Path.Combine(dstManifestDir, VFSPaths.ManifestHashFileName), overwrite: true);
            File.WriteAllText(Path.Combine(targetRoot, VFSPaths.VersionFileName), ver, new UTF8Encoding(false));

            if (includeXmlReport && File.Exists(srcXml))
                File.Copy(srcXml, Path.Combine(dstManifestDir, VFSPaths.ManifestXmlReportFileName), overwrite: true);

            List<VFSPackageInfo> toExport = DiffChangedPackages(currentManifest, baselineManifest);
            ulong totalBytes = 0;

            for (int i = 0; i < toExport.Count; i++)
            {
                VFSPackageInfo pkg = toExport[i];
                string srcPkg = VFSEditorPaths.GetBuildPackagePath(VFSPaths.CurrentPlatform, appVersion, pkg.FileName);
                if (!File.Exists(srcPkg))
                    throw new FileNotFoundException($"构建仓库缺少资源包: {srcPkg}");

                File.Copy(srcPkg, Path.Combine(dstPackagesDir, pkg.FileName), overwrite: true);
                totalBytes += pkg.Size;
            }

            int skipped = currentManifest.Packages.Count - toExport.Count;
            return new OfflinePatchExportResult(
                targetRoot,
                currentManifest.Version,
                baselineManifest?.Version,
                isZip: false,
                toExport.Count,
                skipped,
                totalBytes);
        }

        private static void LogExportSummary(OfflinePatchExportResult res)
        {
            string kindLabel = string.IsNullOrEmpty(res.BaselineVersion)
                ? "纯净完整包"
                : $"增量补丁({res.BaselineVersion} -> {res.TargetVersion})";
            string formatLabel = res.IsZip ? "Zip" : "目录";
            Debug.Log(
                $"[VFS] {kindLabel}（{formatLabel}）导出完成: {res.ExportPath} | " +
                $"导出 {res.ExportedPackageCount} 个包（{VFSUtility.FormatBytes(res.ExportedBytes)}），跳过未变更 {res.SkippedUnchangedCount} 个包。");
        }
    }
}
