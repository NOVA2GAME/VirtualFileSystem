using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
#if VFS_HAS_SBP
using UnityEditor.Build.Pipeline;
using UnityEditor.Build.Pipeline.Interfaces;
using UnityEditor.Build.Pipeline.Tasks;
#endif

namespace Nova.VFS.Editor
{
    public sealed class VFSBuildReport
    {
        public bool Succeeded { get; set; }
        public string Error { get; set; }
        public bool UsedSbp { get; set; }
        public string OutputDirectory { get; set; }
        public VFSManifest Manifest { get; set; }
        public VFSGroupingResult GroupingResult { get; set; }
        public string LargestPackageName { get; set; }
        public ulong LargestPackageBytes { get; set; }
        public double ElapsedSeconds { get; set; }
    }

    /// <summary>
    /// V2 构建管线：
    /// 优先使用独立 Scriptable Build Pipeline (SBP)（支持增量构建缓存、Built-in Shader / MonoScript 自动去重、link.xml）；
    /// 构建产物输出至 VFSBuild/{Platform}/{AppVersion}/（含 version.txt、Manifest/{ResVersion}/、共享 Packages/ 池），与远端 HTTP 100% 同构。
    /// </summary>
    public static class VFSBuildPipeline
    {
        private static VFSGroupingOptions cachedGroupingOptions = new VFSGroupingOptions();

        /// <summary>
        /// 获取当前缓存的自动分包参数对象（默认 2MB / 512KB / 8桶）。
        /// </summary>
        public static VFSGroupingOptions GetGroupingOptions()
        {
            return cachedGroupingOptions;
        }

        /// <summary>
        /// 设置构建管线缓存的自动分包参数；传入 null 时恢复默认值（2MB / 512KB / 8桶）。
        /// 后续 PreviewGrouping() 与 Build() 均通过 CreateOptionsFromSettings() 使用该缓存对象。
        /// </summary>
        public static void SetGroupingOptions(VFSGroupingOptions options)
        {
            cachedGroupingOptions = options ?? new VFSGroupingOptions();
        }
        public static VFSGroupingResult PreviewGrouping()
        {
            VFSDiskStore.SyncWithAssetDatabase();
            Dictionary<string, VFSBuildAssetNode> graph = DependencyGraphBuilder.BuildGraph(VFSDiskStore.Root);
            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, CreateOptionsFromSettings());
            plan.ExternalStrongRefIssues.AddRange(VFSReferenceAuditUtility.ScanExternalStrongReferences(graph));
            return plan;
        }

        public static VFSBuildReport Build(
            string version,
            BuildTarget buildTarget = BuildTarget.StandaloneWindows64,
            bool allowOverwriteExistingVersion = false,
            bool syncLinkXmlToAssets = true)
        {
            double startTime = EditorApplication.timeSinceStartup;
            var report = new VFSBuildReport();

            try
            {
                VFSPlatform targetPlatform = VFSEditorPaths.MapBuildTargetToPlatform(buildTarget);

                string rawAppVersion = PlayerSettings.bundleVersion;
                if (!VFSVersion.TryParse(rawAppVersion, out VFSVersion parsedAppVer))
                    throw new FormatException($"应用版本号（PlayerSettings.bundleVersion）格式非法: '{rawAppVersion}'（仅允许字母、数字、点、下划线与连字符，禁止路径字符与 '..'）。");
                string appVersion = parsedAppVer.Value;
                report.OutputDirectory = VFSEditorPaths.GetBuildOutputDirectory(targetPlatform, appVersion);

                if (string.IsNullOrWhiteSpace(version))
                    throw new FormatException("资源版本号不能为空，请由业务明确指定本次构建的资源版本号。");

                string buildVersion = version.Trim();
                if (!VFSVersion.TryParse(buildVersion, out VFSVersion parsedVer))
                    throw new FormatException($"资源版本号格式非法: '{buildVersion}'（仅允许字母、数字、点、下划线与连字符，禁止路径字符与 '..'）。");

                string verStr = parsedVer.ToString();
                if (!allowOverwriteExistingVersion && File.Exists(VFSEditorPaths.GetBuildManifestBinaryPath(targetPlatform, appVersion, verStr)))
                    throw new InvalidOperationException($"资源版本 '{verStr}' 在当前应用版本 '{appVersion}' 下已存在，禁止覆盖历史构建基线；请使用新版本号或先删除旧版本。");

                VFSDiskStore.SyncWithAssetDatabase();
                Dictionary<string, VFSBuildAssetNode> graph = DependencyGraphBuilder.BuildGraph(VFSDiskStore.Root);
                VFSGroupingResult grouping = VFSBundleGrouper.BuildPlan(graph, CreateOptionsFromSettings());
                grouping.ExternalStrongRefIssues.AddRange(VFSReferenceAuditUtility.ScanExternalStrongReferences(graph));
                report.GroupingResult = grouping;

                if (grouping.ExternalStrongRefIssues.Count > 0)
                {
                    Debug.LogWarning(
                        $"[VFS] 检测到 {grouping.ExternalStrongRefIssues.Count} 处首包强引用冲突（BuildSettings 场景或 Resources 强引用了 VFS 资产），" +
                        "可能导致包体冗余或热更失效，请在「VFS 构建与分析 > 依赖与分包分析」页签查看明细并改为 VFSAssetReference 弱引用。");
                }

                if (grouping.Packages.Count == 0)
                    throw new InvalidOperationException("VFS 目录树中没有可构建的资源。");

                string rawBundleWorkDir = VFSEditorPaths.GetBuildBundleCacheDirectory(targetPlatform);
                string manifestOutDir = VFSEditorPaths.GetBuildManifestDirectory(targetPlatform, appVersion, verStr);
                string packagesOutDir = VFSEditorPaths.GetBuildPackagesDirectory(targetPlatform, appVersion);

                Directory.CreateDirectory(rawBundleWorkDir);
                Directory.CreateDirectory(manifestOutDir);
                // Packages/ 为多版本共享内容寻址池（<PackageName>_<MD5>.pkg），增量追加绝不清空历史版本所需包
                Directory.CreateDirectory(packagesOutDir);

                var abPlanned = new List<PlannedPackage>();
                var rawPlanned = new List<PlannedPackage>();
                for (int i = 0; i < grouping.Packages.Count; i++)
                {
                    if (grouping.Packages[i].PackageType == VFSPackageType.RawFile)
                        rawPlanned.Add(grouping.Packages[i]);
                    else
                        abPlanned.Add(grouping.Packages[i]);
                }

                var finalPackages = new List<VFSPackageInfo>();

                // 1. 构建 AssetBundle & SceneBundle（优先 SBP）
                if (abPlanned.Count > 0)
                {
                    var abBuilds = new AssetBundleBuild[abPlanned.Count];
                    for (int i = 0; i < abPlanned.Count; i++)
                    {
                        abBuilds[i] = new AssetBundleBuild
                        {
                            assetBundleName = abPlanned[i].PackageName,
                            assetNames = abPlanned[i].Assets
                                .Select(a => a.UnityAssetPath)
                                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                                .ToArray()
                        };
                    }

                    Dictionary<string, string[]> builtDeps;
                    bool usedSbp;
                    BuildBundles(abBuilds, rawBundleWorkDir, buildTarget, out builtDeps, out usedSbp);
                    report.UsedSbp = usedSbp;

                    // 将 SBP 生成的 link.xml 同步至 Assets/VFS/Generated/link.xml，确保 IL2CPP Managed Code Stripping 可读取
                    // （自动化测试隔离输出时不触碰工程 Assets/ 目录）
                    if (usedSbp &&
                        syncLinkXmlToAssets &&
                        string.IsNullOrEmpty(VFSEditorPaths.TestBuildOutputDirectoryOverride))
                    {
                        if (SyncGeneratedLinkXmlToAssets(rawBundleWorkDir, VFSEditorPaths.GeneratedLinkXmlFullPath))
                            AssetDatabase.ImportAsset(VFSEditorPaths.GeneratedLinkXmlAssetPath, ImportAssetOptions.Default);
                    }

                    var plannedMap = abPlanned.ToDictionary(p => p.PackageName, StringComparer.OrdinalIgnoreCase);

                    foreach (KeyValuePair<string, string[]> kvp in builtDeps.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        string bundleName = kvp.Key;
                        string builtPath = Path.Combine(rawBundleWorkDir, bundleName);
                        if (!File.Exists(builtPath))
                            continue;

                        string md5 = VFSUtility.ComputeFileMd5Hex(builtPath);
                        ulong size = (ulong)new FileInfo(builtPath).Length;

                        VFSPackageType pkgType = VFSPackageType.AssetBundle;
                        bool isResident =
                            string.Equals(bundleName, VFSManifest.BuiltinShadersPackageName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(bundleName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(bundleName, VFSManifest.MonoScriptsPackageName, StringComparison.OrdinalIgnoreCase);

                        if (plannedMap.TryGetValue(bundleName, out PlannedPackage planned))
                        {
                            pkgType = planned.PackageType;
                            isResident |= planned.IsResident;
                        }

                        string[] sortedDeps = kvp.Value != null && kvp.Value.Length > 0
                            ? kvp.Value.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray()
                            : Array.Empty<string>();

                        var pkgInfo = new VFSPackageInfo(
                            bundleName,
                            pkgType,
                            md5,
                            size,
                            isResident,
                            sortedDeps);

                        string dstPkgPath = VFSEditorPaths.GetBuildPackagePath(targetPlatform, appVersion, pkgInfo.FileName);
                        if (!File.Exists(dstPkgPath) || (ulong)new FileInfo(dstPkgPath).Length != pkgInfo.Size)
                            File.Copy(builtPath, dstPkgPath, overwrite: true);
                        finalPackages.Add(pkgInfo);
                    }
                }

                // 2. 直接拷贝 RawFile（不打 AB）
                for (int i = 0; i < rawPlanned.Count; i++)
                {
                    PlannedPackage rawPkg = rawPlanned[i];
                    if (rawPkg.Assets.Count == 0)
                        continue;

                    string srcFullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, rawPkg.Assets[0].UnityAssetPath);
                    if (!File.Exists(srcFullPath))
                        throw new FileNotFoundException($"RawFile 源文件不存在: {srcFullPath}");

                    string md5 = VFSUtility.ComputeFileMd5Hex(srcFullPath);
                    ulong size = (ulong)new FileInfo(srcFullPath).Length;

                    var pkgInfo = new VFSPackageInfo(
                        rawPkg.PackageName,
                        VFSPackageType.RawFile,
                        md5,
                        size,
                        isResident: false,
                        dependencies: Array.Empty<string>());

                    string dstRawPath = VFSEditorPaths.GetBuildPackagePath(targetPlatform, appVersion, pkgInfo.FileName);
                    if (!File.Exists(dstRawPath) || (ulong)new FileInfo(dstRawPath).Length != pkgInfo.Size)
                        File.Copy(srcFullPath, dstRawPath, overwrite: true);
                    finalPackages.Add(pkgInfo);
                }

                // 3. 归档写出 Manifest/<ResVersion>/（二进制清单 + MD5 + 带可读构建时间与机器码的 XML 报告）并更新 version.txt
                finalPackages.Sort((a, b) => string.Compare(a.PackageName, b.PackageName, StringComparison.OrdinalIgnoreCase));
                var manifest = new VFSManifest(
                    parsedVer.ToString(),
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    finalPackages,
                    grouping.ExplicitAssets,
                    appVersion);

                byte[] manifestBytes = manifest.ToBinary();
                string manifestHash = VFSUtility.ComputeMd5Hex(manifestBytes);
                string xmlReport = manifest.ToXmlReport(GetBuildMachineId());

                File.WriteAllBytes(VFSEditorPaths.GetBuildManifestBinaryPath(targetPlatform, appVersion, verStr), manifestBytes);
                File.WriteAllText(VFSEditorPaths.GetBuildManifestHashPath(targetPlatform, appVersion, verStr), manifestHash, new UTF8Encoding(false));
                File.WriteAllText(VFSEditorPaths.GetBuildManifestXmlReportPath(targetPlatform, appVersion, verStr), xmlReport, new UTF8Encoding(false));
                File.WriteAllText(VFSEditorPaths.GetBuildLatestVersionFilePath(targetPlatform, appVersion), verStr, new UTF8Encoding(false));

                report.Manifest = manifest;
                for (int i = 0; i < manifest.Packages.Count; i++)
                {
                    VFSPackageInfo pkg = manifest.Packages[i];
                    if (pkg.Size > report.LargestPackageBytes)
                    {
                        report.LargestPackageBytes = pkg.Size;
                        report.LargestPackageName = pkg.PackageName;
                    }
                }
                report.Succeeded = true;
                report.ElapsedSeconds = EditorApplication.timeSinceStartup - startTime;

                string largestDesc = string.IsNullOrEmpty(report.LargestPackageName)
                    ? "无"
                    : $"{report.LargestPackageName}({VFSUtility.FormatBytes(report.LargestPackageBytes)})";
                Debug.Log(
                    $"[VFS] 构建成功 ({(report.UsedSbp ? "SBP" : "Builtin")}) | 应用版本={manifest.AppVersion} | 资源版本={manifest.Version} | " +
                    $"包数={manifest.Packages.Count} | 显式资源={manifest.Assets.Count} | " +
                    $"总大小={VFSUtility.FormatBytes(manifest.ComputeTotalPackageSize())} | 最大包={largestDesc} | " +
                    $"场景拆包={grouping.SceneExclusiveSplitPackageCount}({grouping.SceneExclusiveSplitAssetCount}资产) | " +
                    $"叶子分桶={grouping.TinyLeafBucketedAssetCount} | 互引合包={grouping.MergedAssetCycleCount} | 破环={grouping.BrokenCycleCount} | " +
                    $"耗时={report.ElapsedSeconds:F2}s");
            }
            catch (Exception ex)
            {
                report.Succeeded = false;
                report.Error = ex.Message;
                report.ElapsedSeconds = EditorApplication.timeSinceStartup - startTime;
                Debug.LogError($"[VFS] 构建失败: {ex}");
            }

            return report;
        }

        /// <summary>
        /// 将 SBP 生成的 link.xml 同步拷贝到目标路径（内容未变化时不覆写磁盘，避免无意义 SVN/Git 脏变更）。
        /// </summary>
        public static bool SyncGeneratedLinkXmlToAssets(string sourceBundleCacheDir = null, string destinationFullPath = null)
        {
            string srcDir = string.IsNullOrWhiteSpace(sourceBundleCacheDir)
                ? VFSEditorPaths.GetBuildBundleCacheDirectory(VFSPaths.CurrentPlatform)
                : sourceBundleCacheDir;
            string srcPath = Path.Combine(srcDir, "link.xml");
            if (!File.Exists(srcPath))
                return false;

            string dstPath = string.IsNullOrWhiteSpace(destinationFullPath)
                ? VFSEditorPaths.GeneratedLinkXmlFullPath
                : destinationFullPath;

            string srcContent = File.ReadAllText(srcPath, Encoding.UTF8);
            if (File.Exists(dstPath))
            {
                string existingContent = File.ReadAllText(dstPath, Encoding.UTF8);
                if (string.Equals(existingContent, srcContent, StringComparison.Ordinal))
                    return false;
            }

            string dstDir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            File.WriteAllText(dstPath, srcContent, new UTF8Encoding(false));
            return true;
        }

        private static string GetBuildMachineId()
        {
            string id = SystemInfo.deviceUniqueIdentifier;
            if (!string.IsNullOrWhiteSpace(id) &&
                !string.Equals(id, SystemInfo.unsupportedIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return id.Trim();
            }

            return VFSUtility.ComputeMd5Hex(Environment.MachineName ?? "unknown");
        }

        private static VFSGroupingOptions CreateOptionsFromSettings()
        {
            return cachedGroupingOptions;
        }

        private static void BuildBundles(
            AssetBundleBuild[] builds,
            string workDir,
            BuildTarget buildTarget,
            out Dictionary<string, string[]> bundleDependencies,
            out bool usedSbp)
        {
            bundleDependencies = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

#if VFS_HAS_SBP
            usedSbp = true;
            BuildTargetGroup targetGroup = BuildPipeline.GetBuildTargetGroup(buildTarget);
            var buildParams = new BundleBuildParameters(buildTarget, targetGroup, workDir)
            {
                BundleCompression = BuildCompression.LZ4,
                UseCache = true,
                WriteLinkXML = true
            };

            var content = new BundleBuildContent(builds);
            IList<IBuildTask> tasks = CreateSbpTasks();
            ReturnCode exitCode = ContentPipeline.BuildAssetBundles(buildParams, content, out IBundleBuildResults results, tasks);
            if (exitCode < ReturnCode.Success || results == null)
                throw new InvalidOperationException($"SBP 构建失败，返回码: {exitCode}");

            foreach (KeyValuePair<string, UnityEngine.Build.Pipeline.BundleDetails> kvp in results.BundleInfos)
            {
                bundleDependencies[kvp.Key] = kvp.Value.Dependencies ?? Array.Empty<string>();
            }
#else
            usedSbp = false;
            AssetBundleManifest abm = BuildPipeline.BuildAssetBundles(
                workDir,
                builds,
                BuildAssetBundleOptions.ChunkBasedCompression,
                buildTarget);
            if (abm == null)
                throw new InvalidOperationException("Unity BuildPipeline.BuildAssetBundles 返回空清单。");

            string[] allBundles = abm.GetAllAssetBundles();
            for (int i = 0; i < allBundles.Length; i++)
            {
                string name = allBundles[i];
                bundleDependencies[name] = abm.GetDirectDependencies(name) ?? Array.Empty<string>();
            }
#endif
        }

#if VFS_HAS_SBP
        private static IList<IBuildTask> CreateSbpTasks()
        {
            IList<IBuildTask> tasks = DefaultBuildTasks.Create(DefaultBuildTasks.Preset.AssetBundleShaderAndScriptExtraction);
            // 将 SBP 内置抽取的 Shader 与 MonoScript 包重命名为 VFS 规范常驻包名
            for (int i = 0; i < tasks.Count; i++)
            {
                if (tasks[i] is CreateBuiltInShadersBundle)
                    tasks[i] = new CreateBuiltInShadersBundle(VFSManifest.BuiltinShadersPackageName);
                else if (tasks[i] is CreateMonoScriptBundle)
                    tasks[i] = new CreateMonoScriptBundle(VFSManifest.MonoScriptsPackageName);
            }
            return tasks;
        }
#endif
    }
}
