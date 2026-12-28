using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Nova.VFS.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.EditMode
{
    /// <summary>
    /// 当前阶段（配置读取 -> 依赖分包分析与强引用审计 -> 真实 SBP 构建与产物校验）的 EditMode 实景回归测试套件。
    /// - [Category("Daily")]：毫秒~秒级日常回归（不触发打包）。
    /// - [Category("Build")]：真实 SBP 构建与产物/稳定性回归（输出重定向到隔离临时目录，不覆写 VFSBuild/Windows）。
    /// </summary>
    public sealed class VFSProjectFixtureRegressionTests
    {
        private const string HeroPath = "Assets/VirtualFileSystemLab/Content/01_ExplicitAndInline/Hero.prefab";
        private const string HeroMatPath = "Assets/VirtualFileSystemLab/Content/01_ExplicitAndInline/Hero_Only.mat";
        private const string HeroTexPath = "Assets/VirtualFileSystemLab/Content/01_ExplicitAndInline/Hero_Only.png";
        private const string BossPath = "Assets/VirtualFileSystemLab/Content/02_ExplicitChain/Boss.prefab";
        private const string WeaponPath = "Assets/VirtualFileSystemLab/Content/02_ExplicitChain/Weapon.prefab";
        private const string WeaponTexPath = "Assets/VirtualFileSystemLab/Content/02_ExplicitChain/Weapon_Only.png";
        private const string Icon01Path = "Assets/VirtualFileSystemLab/Content/03_MergeIcons/Icon_01.png";
        private const string Icon02Path = "Assets/VirtualFileSystemLab/Content/03_MergeIcons/Icon_02.png";
        private const string BigTexPath = "Assets/VirtualFileSystemLab/Content/04_SharedLarge/Shared_Big2K.png";
        private const string SharedMatPath = "Assets/VirtualFileSystemLab/Content/05_SharedDir/BossMat/Shared_Boss.mat";
        private const string MidDirTag = "SharedDir:Assets/VirtualFileSystemLab/Content/05_SharedDir/MidTextures";
        private const string IncludePath = "Assets/VirtualFileSystemLab/Content/07_Shaders/VFS_TestCommon.cginc";
        private const string ShaderPath = "Assets/VirtualFileSystemLab/Content/07_Shaders/VFS_TestUnlit.shader";
        private const string VariantsPath = "Assets/VirtualFileSystemLab/Content/07_Shaders/VFS_TestVariants.shadervariants";
        private const string CycleAPath = "Assets/VirtualFileSystemLab/Content/08_TrueAssetCycle/CycleA.prefab";
        private const string CycleBPath = "Assets/VirtualFileSystemLab/Content/08_TrueAssetCycle/CycleB.prefab";
        private const string RefToBBigPath = "Assets/VirtualFileSystemLab/Content/09_PackageCycle/DirA/RefToB_Big.asset";
        private const string CoinPath = "Assets/VirtualFileSystemLab/Content/10_MultiPath/Common_Coin.prefab";
        private const string SpriteSheetPath = "Assets/VirtualFileSystemLab/Content/11_SubAssets/Test_SpriteSheet.png";
        private const string LevelAPath = "Assets/VirtualFileSystemLab/Content/12_ScenesAndRaw/VFS_LevelA.unity";
        private const string LevelBPath = "Assets/VirtualFileSystemLab/Content/12_ScenesAndRaw/VFS_LevelB.unity";
        private const string ConfigPath = "Assets/VirtualFileSystemLab/Content/12_ScenesAndRaw/TestConfig.bin";
        private const string BlobPath = "Assets/VirtualFileSystemLab/Content/12_ScenesAndRaw/TestBlob.dat";

        [Test]
        [Category("Daily")]
        public void EditorConfig_NoBuiltInDefaultDisk_XmlSingleSourceOfTruth_GuidIndex_AndSubAssetImport()
        {
            string testDiskXmlPath = RequireTestDiskXml();

            // 1. XML 单一真相源校验：不写冗余 Path，物理资产与引用目录仅存 Guid
            string rawXml = File.ReadAllText(testDiskXmlPath);
            Assert.IsTrue(rawXml.Contains("<VFSDisk Name=\"TestVFS\">"));
            Assert.IsFalse(rawXml.Contains("Path="), "扁平 XML 不应包含冗余 Path 属性。");

            // 2. 不再自动补建内置 Default 磁盘；已有磁盘按字典序排列、无重名冲突、O(1) GUID 索引与多路径索引完整
            VFSTreeNode root = VFSDiskStore.LoadAll();
            List<VFSTreeNode> disks = VFSDiskStore.GetDisks(root);
            Assert.GreaterOrEqual(disks.Count, 1);
            Assert.IsFalse(disks.Any(d => string.Equals(d.Name, "Default", StringComparison.OrdinalIgnoreCase)),
                "取消内置 Default 磁盘后，LoadAll 不应自动补建 Default 磁盘。");
            Assert.IsTrue(disks.Any(d => string.Equals(d.Name, "TestVFS", StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual(0, root.ValidateTreeConflicts(), "TestVFS 配置不应存在同目录重名冲突。");

            // 同盘子树中已以 Asset 存在的资产，若以 Raw 模式加入该盘应判定为就地升级 AssetAndRaw
            VFSTreeNode testDisk = disks.First(d => string.Equals(d.Name, "TestVFS", StringComparison.OrdinalIgnoreCase));
            string heroGuid = AssetDatabase.AssetPathToGUID(HeroPath);
            Assert.IsTrue(VFSDiskStore.WillUpgradeExistingAssetInDisk(testDisk, heroGuid, VFSRawMode.RawOnly),
                "TestVFS 子树中已有 Asset 模式的 Hero，按 Raw 模式加入该盘应触发就地升级 AssetAndRaw。");

            string coinGuid = AssetDatabase.AssetPathToGUID(CoinPath);
            Assert.IsTrue(VFSDiskStore.HasGuid(coinGuid));
            Assert.IsTrue(VFSDiskStore.TryFindNodesByGuid(coinGuid, out IReadOnlyList<VFSTreeNode> coinNodes));
            Assert.AreEqual(2, coinNodes.Count, "Common_Coin 应在 TestVFS 中挂载两条虚拟路径。");

            // 3. ReferenceFolder 03_MergeIcons 自动扫描出 12 张图标
            Assert.IsTrue(VFSDiskStore.TryFindNodeByVfsPath("TestVFS/03_MergeIcons", out VFSTreeNode mergeNode));
            Assert.AreEqual(VFSNodeType.ReferenceFolder, mergeNode.NodeType);
            Assert.IsTrue(mergeNode.MergeFolderIntoBundle);
            Assert.AreEqual(12, mergeNode.Children.Count);

            // 4. Multiple Sprite 子资产导入完整且主资产已纳入 VFS
            string spriteGuid = AssetDatabase.AssetPathToGUID(SpriteSheetPath);
            Assert.IsTrue(VFSDiskStore.HasGuid(spriteGuid), "Test_SpriteSheet.png 应已纳入 TestVFS。");
            string[] subSpriteNames = AssetDatabase.LoadAllAssetRepresentationsAtPath(SpriteSheetPath)
                .OfType<Sprite>()
                .Select(s => s.name)
                .ToArray();
            CollectionAssert.IsSupersetOf(subSpriteNames, new[] { "Slice_Red", "Slice_Green", "Slice_Blue", "Slice_Yellow" });
        }

        [Test]
        [Category("Daily")]
        public void Analysis_TestVFSConfig_CoversAllTwelveBundlingAndGraphRules()
        {
            RequireTestDiskXml();

            VFSDiskStore.LoadAll();
            VFSGroupingResult plan = VFSBuildPipeline.PreviewGrouping();
            Assert.IsNotNull(plan);
            Assert.Greater(plan.Packages.Count, 0);

            PlannedPackage FindOwner(string unityPath) =>
                plan.Packages.FirstOrDefault(p => p.Assets.Any(a => string.Equals(a.UnityAssetPath, unityPath, StringComparison.OrdinalIgnoreCase)));

            // 1. 显式单包 + 独占内联
            PlannedPackage heroPkg = FindOwner(HeroPath);
            Assert.IsNotNull(heroPkg);
            Assert.IsTrue(heroPkg.InlinedImplicitAssets.Any(a => a.UnityAssetPath == HeroMatPath));
            Assert.IsTrue(heroPkg.InlinedImplicitAssets.Any(a => a.UnityAssetPath == HeroTexPath));

            // 2. 显式链不误拆对方独占依赖
            PlannedPackage bossPkg = FindOwner(BossPath);
            PlannedPackage weaponPkg = FindOwner(WeaponPath);
            Assert.IsNotNull(bossPkg);
            Assert.IsNotNull(weaponPkg);
            Assert.AreNotEqual(bossPkg.PackageName, weaponPkg.PackageName);
            Assert.IsTrue(weaponPkg.InlinedImplicitAssets.Any(a => a.UnityAssetPath == WeaponTexPath));
            Assert.IsNull(FindOwner(WeaponTexPath), "Weapon 独占贴图不应被误拆为共享包。");

            // 3. 合并打包目录 + ReferenceFolder 稀疏 RawMode（Icon_01=AssetAndRaw 保留合并且双份导出，Icon_02=RawOnly 排除出合并包）
            PlannedPackage mergePkg = plan.Packages.FirstOrDefault(p =>
                p.GroupingTag != null && p.GroupingTag.IndexOf("03_MergeIcons", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.IsNotNull(mergePkg);
            Assert.AreEqual(11, mergePkg.Assets.Count, "Icon_02 为 RawOnly 应从合并包排除，剩余 11 张图标（含 AssetAndRaw 的 Icon_01）。");
            Assert.IsTrue(mergePkg.Assets.Any(a => string.Equals(a.UnityAssetPath, Icon01Path, StringComparison.OrdinalIgnoreCase)),
                "AssetAndRaw 的 Icon_01 必须保留在 MergeBundle 内。");
            Assert.IsFalse(mergePkg.Assets.Any(a => string.Equals(a.UnityAssetPath, Icon02Path, StringComparison.OrdinalIgnoreCase)),
                "RawOnly 的 Icon_02 不应进入 MergeBundle。");

            PlannedPackage icon01RawPkg = plan.Packages.FirstOrDefault(p =>
                p.PackageType == VFSPackageType.RawFile &&
                p.Assets.Any(a => string.Equals(a.UnityAssetPath, Icon01Path, StringComparison.OrdinalIgnoreCase)));
            PlannedPackage icon02RawPkg = plan.Packages.FirstOrDefault(p =>
                p.PackageType == VFSPackageType.RawFile &&
                p.Assets.Any(a => string.Equals(a.UnityAssetPath, Icon02Path, StringComparison.OrdinalIgnoreCase)));
            Assert.IsNotNull(icon01RawPkg, "AssetAndRaw 的 Icon_01 必须额外生成独立 RawFile 包。");
            Assert.IsNotNull(icon02RawPkg, "RawOnly 的 Icon_02 必须生成独立 RawFile 包。");

            // 4. 大共享单文件 (>= 2MB) 独立成包
            PlannedPackage bigPkg = FindOwner(BigTexPath);
            Assert.IsNotNull(bigPkg);
            Assert.AreEqual("SharedLarge", bigPkg.GroupingTag);
            Assert.AreEqual(1, bigPkg.Assets.Count);

            // 5. SharedDir：非纯叶子小材质不进叶子桶 + 中等纯叶子目录 (>= 512KB) 保留目录包
            PlannedPackage bossMatPkg = FindOwner(SharedMatPath);
            Assert.IsNotNull(bossMatPkg);
            Assert.IsTrue(bossMatPkg.GroupingTag.StartsWith("SharedDir:", StringComparison.Ordinal));
            PlannedPackage midPkg = plan.Packages.FirstOrDefault(p => string.Equals(p.GroupingTag, MidDirTag, StringComparison.OrdinalIgnoreCase));
            Assert.IsNotNull(midPkg);
            Assert.AreEqual(3, midPkg.Assets.Count);

            // 6. 16 个极小纯叶子进最多 8 个固定 GUID 桶
            List<PlannedPackage> tinyBuckets = plan.Packages.Where(p => p.GroupingTag == "SharedTinyLeafBucket").ToList();
            Assert.Greater(tinyBuckets.Count, 0);
            Assert.LessOrEqual(tinyBuckets.Count, 8);
            Assert.GreaterOrEqual(plan.TinyLeafBucketedAssetCount, 16);

            // 7. 自定义 Shader / Variants 进常驻包，.cginc 被过滤
            PlannedPackage shaderPkg = FindOwner(ShaderPath);
            Assert.IsNotNull(shaderPkg);
            Assert.IsTrue(shaderPkg.IsResident);
            Assert.AreEqual(VFSManifest.CustomShadersPackageName, shaderPkg.PackageName);
            Assert.AreSame(shaderPkg, FindOwner(VariantsPath));
            Assert.IsNull(FindOwner(IncludePath), ".cginc 编译期头文件不应进入运行时分包。");

            // 8. 真实资产级互引（Tarjan SCC 合入同一包）
            Assert.GreaterOrEqual(plan.MergedAssetCycleCount, 1);
            PlannedPackage cycleAPkg = FindOwner(CycleAPath);
            PlannedPackage cycleBPkg = FindOwner(CycleBPath);
            Assert.IsNotNull(cycleAPkg);
            Assert.AreSame(cycleAPkg, cycleBPkg, "CycleA 与 CycleB 真实互引必须合并为同一包。");

            // 9. 包级假环拆出更大肇事资产 RefToB_Big，且全图构成严格无环 DAG
            Assert.GreaterOrEqual(plan.BrokenCycleCount, 1);
            PlannedPackage brokenPkg = FindOwner(RefToBBigPath);
            Assert.IsNotNull(brokenPkg);
            Assert.AreEqual("CycleBroken", brokenPkg.GroupingTag);
            AssertPlannedGraphIsStrictDag(plan.Packages);

            // 10. 同 GUID 多路径（CoinsA & CoinsB）物理仅打 1 包，清单两条路径均保留
            PlannedPackage coinPkg = FindOwner(CoinPath);
            Assert.IsNotNull(coinPkg);
            List<VFSAssetInfo> coinEntries = plan.ExplicitAssets
                .Where(a => string.Equals(a.UnityAssetPath, CoinPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.AreEqual(2, coinEntries.Count);
            Assert.IsTrue(coinEntries.Any(a => string.Equals(a.VfsPath, "TestVFS/CoinsA/Common_Coin", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(coinEntries.Any(a => string.Equals(a.VfsPath, "TestVFS/CoinsB/Common_Coin", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(coinEntries.All(a => a.PackageName == coinPkg.PackageName));

            // 11. Multiple Sprite 主资产已入显式包
            PlannedPackage spritePkg = FindOwner(SpriteSheetPath);
            Assert.IsNotNull(spritePkg);

            // 12. Scene 独立分包 + RawFile 独立原文件
            PlannedPackage levelAPkg = FindOwner(LevelAPath);
            PlannedPackage levelBPkg = FindOwner(LevelBPath);
            Assert.IsNotNull(levelAPkg);
            Assert.IsNotNull(levelBPkg);
            Assert.AreEqual(VFSPackageType.SceneBundle, levelAPkg.PackageType);
            Assert.AreEqual(VFSPackageType.SceneBundle, levelBPkg.PackageType);
            Assert.AreNotSame(levelAPkg, levelBPkg);

            PlannedPackage cfgPkg = FindOwner(ConfigPath);
            PlannedPackage blobPkg = FindOwner(BlobPath);
            Assert.IsNotNull(cfgPkg);
            Assert.IsNotNull(blobPkg);
            Assert.AreEqual(VFSPackageType.RawFile, cfgPkg.PackageType);
            Assert.AreEqual(VFSPackageType.RawFile, blobPkg.PackageType);
        }

        [Test]
        [Category("Daily")]
        public void Analysis_StrongReferenceAudit_DetectsResourcesAndBuildSettingsScene()
        {
            RequireTestDiskXml();

            const string resourcesDir = "Assets/VirtualFileSystemLab/Content/Resources";
            const string tempMatPath = resourcesDir + "/_VfsAuditTempStrongRef.mat";
            EditorBuildSettingsScene[] originalScenes = EditorBuildSettings.scenes;

            try
            {
                string fullResourcesDir = Path.Combine(VFSEditorPaths.ProjectRootPath, resourcesDir);
                Directory.CreateDirectory(fullResourcesDir);

                Texture2D heroTex = AssetDatabase.LoadAssetAtPath<Texture2D>(HeroTexPath);
                Assert.IsNotNull(heroTex, $"缺少必需测试贴图: {HeroTexPath}");

                Shader unlit = Shader.Find("Unlit/Texture") ?? Shader.Find("Standard");
                Assert.IsNotNull(unlit);
                var tempMat = new Material(unlit) { mainTexture = heroTex };
                AssetDatabase.CreateAsset(tempMat, tempMatPath);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                var updatedScenes = new List<EditorBuildSettingsScene>(originalScenes);
                if (!updatedScenes.Any(s => string.Equals(s.path, LevelAPath, StringComparison.OrdinalIgnoreCase) && s.enabled))
                    updatedScenes.Add(new EditorBuildSettingsScene(LevelAPath, true));
                EditorBuildSettings.scenes = updatedScenes.ToArray();

                VFSDiskStore.LoadAll();
                VFSGroupingResult plan = VFSBuildPipeline.PreviewGrouping();

                Assert.IsTrue(
                    plan.ExternalStrongRefIssues.Any(i =>
                        i.SourceKind == "Resources" &&
                        string.Equals(i.SourceUnityPath, tempMatPath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(i.ReferencedVfsUnityPath, HeroTexPath, StringComparison.OrdinalIgnoreCase)),
                    "Resources 强引用 VFS 依赖贴图必须被强引用审计检出。");

                Assert.IsTrue(
                    plan.ExternalStrongRefIssues.Any(i =>
                        i.SourceKind == "BuildSettings Scene" &&
                        string.Equals(i.SourceUnityPath, LevelAPath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(i.ReferencedVfsUnityPath, LevelAPath, StringComparison.OrdinalIgnoreCase)),
                    "BuildSettings 启用的场景命中 VFS 资产时必须被强引用审计检出。");
            }
            finally
            {
                EditorBuildSettings.scenes = originalScenes;
                if (File.Exists(Path.Combine(VFSEditorPaths.ProjectRootPath, tempMatPath)))
                    AssetDatabase.DeleteAsset(tempMatPath);
                AssetDatabase.Refresh();
            }
        }

        [Test]
        [Category("Daily")]
        public void AnalysisAndBuild_RejectSiblingConflictsAndInvalidVersion()
        {
            // 1. 同目录重名冲突必须阻断依赖图扫描
            var badRoot = new VFSTreeNode(0, VFSNodeType.Root, "Root");
            var disk = new VFSTreeNode(1, VFSNodeType.Disk, "ConflictDisk");
            disk.AddChild(new VFSTreeNode(2, VFSNodeType.Asset, "Dup") { Guid = "g1" });
            disk.AddChild(new VFSTreeNode(3, VFSNodeType.Asset, "dup") { Guid = "g2" });
            badRoot.AddChild(disk);

            Assert.Throws<InvalidOperationException>(() => DependencyGraphBuilder.BuildGraph(badRoot));

            // 2. 非法版本号（含路径穿越/斜杠）必须明确返回构建失败（不产出残缺文件）
            using (CreateIsolatedBuildOutputScope(out string tempOutDir))
            {
                LogAssert.Expect(LogType.Error, new Regex(@"\[VFS\] 构建失败:"));
                VFSBuildReport report = VFSBuildPipeline.Build("../bad/version");
                Assert.IsFalse(report.Succeeded);
                Assert.IsNotEmpty(report.Error);
                Assert.IsFalse(File.Exists(Path.Combine(tempOutDir, VFSPaths.RemoteVersionFileName)));
            }
        }

        [Test]
        [Category("Build")]
        public void BuildPipeline_ProducesVerifiedManifestHashAndPkgArtifacts()
        {
            RequireTestDiskXml();

            using (CreateIsolatedBuildOutputScope(out _))
            {
                VFSDiskStore.LoadAll();
                VFSBuildReport report = VFSBuildPipeline.Build("1.0.0");
                Assert.IsTrue(report.Succeeded, report.Error);
                Assert.IsTrue(report.UsedSbp, "当前工程已配置 SBP，构建必须实际走 SBP 管线而非静默回退内置 BuildPipeline。");
                Assert.IsNotNull(report.Manifest);

                // 1. version.txt、归档清单二进制、Hash 文件与带可读构建日期的 XML 报告全部落地且哈希一致
                string appVer = VFSEditorPaths.CurrentAppVersion;
                string latestVerPath = VFSEditorPaths.GetBuildLatestVersionFilePath(VFSPlatform.Windows, appVer);
                Assert.IsTrue(File.Exists(latestVerPath), "缺少 version.txt");
                Assert.AreEqual("1.0.0", File.ReadAllText(latestVerPath).Trim());

                string binPath = VFSEditorPaths.GetBuildManifestBinaryPath(VFSPlatform.Windows, appVer, "1.0.0");
                string hashPath = VFSEditorPaths.GetBuildManifestHashPath(VFSPlatform.Windows, appVer, "1.0.0");
                string xmlPath = VFSEditorPaths.GetBuildManifestXmlReportPath(VFSPlatform.Windows, appVer, "1.0.0");
                Assert.IsTrue(File.Exists(binPath), "缺少 Manifest/1.0.0/vfs_manifest.bin");
                Assert.IsTrue(File.Exists(hashPath), "缺少 Manifest/1.0.0/vfs_manifest.hash");
                Assert.IsTrue(File.Exists(xmlPath), "缺少 Manifest/1.0.0/vfs_manifest_report.xml");

                string xmlContent = File.ReadAllText(xmlPath);
                Assert.IsTrue(xmlContent.Contains($"AppVersion=\"{VFSEditorPaths.CurrentAppVersion}\""), "XML 报告应包含底座 AppVersion。");
                Assert.IsTrue(xmlContent.Contains("ResVersion=\"1.0.0\""), "XML 报告应使用 ResVersion 属性。");
                Assert.IsTrue(xmlContent.Contains("BuildTime="), "XML 报告应包含可读构建时间 BuildTime。");
                Assert.IsTrue(xmlContent.Contains("BuildMachineId="), "XML 报告应包含构建机器码 BuildMachineId。");

                byte[] manifestBytes = File.ReadAllBytes(binPath);
                string hashText = File.ReadAllText(hashPath).Trim();
                Assert.AreEqual(VFSUtility.ComputeMd5Hex(manifestBytes), hashText, "vfs_manifest.hash 与二进制内容 MD5 不一致。");

                VFSManifest decoded = VFSManifest.FromBinary(manifestBytes);
                Assert.AreEqual(VFSEditorPaths.CurrentAppVersion, decoded.AppVersion);
                Assert.AreEqual("1.0.0", decoded.Version);
                Assert.AreEqual(report.Manifest.Packages.Count, decoded.Packages.Count);
                Assert.AreEqual(report.Manifest.Assets.Count, decoded.Assets.Count);

                // 2. 清单内每个包对应的磁盘 .pkg 产物均存在、后缀为 .pkg、大小与 MD5 完全吻合
                for (int i = 0; i < decoded.Packages.Count; i++)
                {
                    VFSPackageInfo pkg = decoded.Packages[i];
                    Assert.IsTrue(pkg.FileName.EndsWith(VFSPaths.PackageFileExtension, StringComparison.OrdinalIgnoreCase),
                        $"包文件未带 .pkg 后缀: {pkg.FileName}");

                    string pkgFullPath = VFSEditorPaths.GetBuildPackagePath(VFSPlatform.Windows, appVer, pkg.FileName);
                    Assert.IsTrue(File.Exists(pkgFullPath), $"构建产物缺失包文件: {pkgFullPath}");
                    Assert.AreEqual(pkg.Size, (ulong)new FileInfo(pkgFullPath).Length, $"包体积不匹配: {pkg.FileName}");
                    Assert.AreEqual(pkg.Hash, VFSUtility.ComputeFileMd5Hex(pkgFullPath), $"包 MD5 不匹配: {pkg.FileName}");
                }

                // 3. 最终构建清单的包依赖闭合且构成严格无环 DAG
                AssertManifestPackagesClosedDag(decoded);

                // 4. 所有显式资产均映射到有效包，且 (VfsPath, Kind) 联合键全局唯一（不区分大小写）
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < decoded.Assets.Count; i++)
                {
                    VFSAssetInfo asset = decoded.Assets[i];
                    Assert.IsTrue(seenKeys.Add($"{asset.VfsPath}|{asset.Kind}"),
                        $"清单存在重复 (VfsPath, Kind): {asset.VfsPath} [{asset.Kind}]");
                    Assert.IsTrue(decoded.TryGetPackage(asset.PackageName, out _),
                        $"显式资产 '{asset.VfsPath}' 引用了清单中不存在的包 '{asset.PackageName}'。");
                }

                // 5. 常驻包标记正确（CustomShader 必存在，SBP 自动抽取的 BuiltinShader / MonoScripts 若存在必为常驻）
                Assert.IsTrue(decoded.TryGetPackage(VFSManifest.CustomShadersPackageName, out VFSPackageInfo shaderPkg));
                Assert.IsTrue(shaderPkg.IsResident);
                if (decoded.TryGetPackage(VFSManifest.BuiltinShadersPackageName, out VFSPackageInfo builtinPkg))
                    Assert.IsTrue(builtinPkg.IsResident, "vfs_builtin_shaders 必须标记为常驻包。");
                if (decoded.TryGetPackage(VFSManifest.MonoScriptsPackageName, out VFSPackageInfo monoPkg))
                    Assert.IsTrue(monoPkg.IsResident, "vfs_monoscripts 必须标记为常驻包。");

                // 6. 多路径同 GUID 在构建清单中指向同一个 .pkg；Multiple Sprite 主资产在清单内且包有效
                Assert.IsTrue(decoded.TryGetAssetByPath("TestVFS/CoinsA/Common_Coin", out VFSAssetInfo coinA));
                Assert.IsTrue(decoded.TryGetAssetByPath("TestVFS/CoinsB/Common_Coin", out VFSAssetInfo coinB));
                Assert.AreEqual(coinA.Guid, coinB.Guid);
                Assert.AreEqual(coinA.PackageName, coinB.PackageName);

                string spriteGuid = AssetDatabase.AssetPathToGUID(SpriteSheetPath);
                Assert.IsTrue(decoded.TryGetAssetByGuid(spriteGuid, out VFSAssetInfo spriteAsset));
                Assert.IsTrue(decoded.TryGetPackage(spriteAsset.PackageName, out _));

                // 7. RawFile（含 DefaultAsset 自动 Raw、AssetAndRaw 冗余 Raw、RawOnly）构建产物与磁盘源文件逐字节一致
                AssertRawArtifactMatchesSource(decoded, "TestVFS/TestConfig", ConfigPath);
                AssertRawArtifactMatchesSource(decoded, "TestVFS/TestBlob", BlobPath);
                AssertRawArtifactMatchesSource(decoded, "TestVFS/03_MergeIcons/Icon_01", Icon01Path);
                AssertRawArtifactMatchesSource(decoded, "TestVFS/03_MergeIcons/Icon_02", Icon02Path);
                Assert.IsTrue(decoded.TryGetAssetByPath("TestVFS/03_MergeIcons/Icon_01", rawFile: false, out VFSAssetInfo icon01Ab));
                Assert.AreEqual(VFSAssetKind.Asset, icon01Ab.Kind);
                Assert.IsFalse(decoded.TryGetAssetByPath("TestVFS/03_MergeIcons/Icon_02", rawFile: false, out _),
                    "RawOnly 的 Icon_02 不应出现在普通资产索引表中。");
            }
        }

        [Test]
        [Category("Build")]
        public void BuildPipeline_RepeatedBuilds_ProduceStablePackageHashesAndDependencies()
        {
            RequireTestDiskXml();

            using (CreateIsolatedBuildOutputScope(out _))
            {
                VFSDiskStore.LoadAll();
                VFSBuildReport first = VFSBuildPipeline.Build("1.0.0");
                Assert.IsTrue(first.Succeeded, first.Error);
                Assert.IsTrue(first.UsedSbp);

                VFSBuildReport second = VFSBuildPipeline.Build("1.0.1");
                Assert.IsTrue(second.Succeeded, second.Error);
                Assert.IsTrue(second.UsedSbp);

                // 忽略版本号与清单时间戳，比对所有包的名称、类型、常驻标记、体积、MD5 与依赖集合完全稳定
                static string SnapshotPackages(VFSManifest manifest)
                {
                    return string.Join("\n", manifest.Packages
                        .OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase)
                        .Select(p =>
                        {
                            string deps = string.Join(",", p.Dependencies.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
                            return $"{p.PackageName}|{p.PackageType}|{p.IsResident}|{p.Size}|{p.Hash}|D=[{deps}]";
                        }));
                }

                Assert.AreEqual(
                    SnapshotPackages(first.Manifest),
                    SnapshotPackages(second.Manifest),
                    "未修改资产时连续两次 SBP 构建产出的包哈希或依赖关系发生了漂移。");
            }
        }

        [Test]
        [Category("Build")]
        public void VersionArchive_ExplicitVersions_OverwriteGuard_ZipExport_AndOrphanCleanup()
        {
            RequireTestDiskXml();

            using (CreateIsolatedBuildOutputScope(out string tempRepoDir))
            {
                VFSDiskStore.LoadAll();
                string appVer = VFSEditorPaths.CurrentAppVersion;

                // 1. 业务显式指定资源版本号（不强绑定 x.y.z），空版本号拒绝，历史版本完整留档
                LogAssert.Expect(LogType.Error, new Regex(@"\[VFS\] 构建失败:"));
                VFSBuildReport emptyBuild = VFSBuildPipeline.Build("");
                Assert.IsFalse(emptyBuild.Succeeded, "未指定资源版本号必须明确报错阻断。");

                VFSBuildReport b1 = VFSBuildPipeline.Build("r1");
                Assert.IsTrue(b1.Succeeded, b1.Error);
                Assert.AreEqual("r1", b1.Manifest.Version);
                Assert.AreEqual(appVer, b1.Manifest.AppVersion);

                VFSBuildReport b2 = VFSBuildPipeline.Build("r2");
                Assert.IsTrue(b2.Succeeded, b2.Error);
                Assert.AreEqual("r2", b2.Manifest.Version);
                Assert.AreEqual("r2", VFSDeploymentUtility.GetLatestBuiltVersion());

                // 1b. 防呆 #1：尝试构建已存在历史版本号必须被拦截，绝不覆盖旧基线
                LogAssert.Expect(LogType.Error, new Regex(@"\[VFS\] 构建失败:"));
                VFSBuildReport dupBuild = VFSBuildPipeline.Build("r1");
                Assert.IsFalse(dupBuild.Succeeded, "已存在的历史版本默认必须禁止覆盖。");

                List<VFSBuiltVersionInfo> history = VFSDeploymentUtility.ListBuiltVersions();
                Assert.AreEqual(2, history.Count);
                Assert.IsTrue(history.Any(v => v.ResVersion == "r1" && v.AppVersion == appVer && !v.IsLatest));
                Assert.IsTrue(history.Any(v => v.ResVersion == "r2" && v.AppVersion == appVer && v.IsLatest));

                // 2. 导出指定版本为统一标准 Zip（离线/远端通用：version.txt + Manifest/<ver>/ + Packages/）并校验压缩包结构纯净完整
                string fullZip = Path.Combine(tempRepoDir, "export_full.zip");
                string incZip = Path.Combine(tempRepoDir, "export_inc.zip");

                OfflinePatchExportResult fullRes = VFSDeploymentUtility.ExportVersionPackage("r2", fullZip, asZip: true);
                Assert.IsTrue(fullRes.IsZip && File.Exists(fullZip));
                Assert.AreEqual(b2.Manifest.Packages.Count, fullRes.ExportedPackageCount);
                using (ZipArchive z = ZipFile.OpenRead(fullZip))
                {
                    Assert.IsTrue(z.Entries.Any(e => e.FullName.Replace('\\', '/') == "version.txt"));
                    Assert.IsTrue(z.Entries.Any(e => e.FullName.Replace('\\', '/') == "Manifest/r2/vfs_manifest.bin"));
                    Assert.IsTrue(z.Entries.Any(e => e.FullName.Replace('\\', '/') == "Manifest/r2/vfs_manifest_report.xml"));
                }

                // 3. 防呆 #6：增量导出前只读 Diff 预览与实际增量 Zip 导出一致
                IncrementalDiffPreview diffPreview = VFSDeploymentUtility.PreviewIncrementalDiff("r1", "r2");
                Assert.IsTrue(diffPreview.IsValid);
                Assert.AreEqual(0, diffPreview.ChangedPackageCount);
                Assert.AreEqual(b2.Manifest.Packages.Count, diffPreview.SkippedPackageCount);
                Assert.AreEqual(0UL, diffPreview.ChangedBytes);

                OfflinePatchExportResult incRes = VFSDeploymentUtility.ExportIncrementalPatch("r1", "r2", incZip, asZip: true);
                Assert.AreEqual(0, incRes.ExportedPackageCount);
                Assert.AreEqual(b2.Manifest.Packages.Count, incRes.SkippedUnchangedCount);
                Assert.IsTrue(File.Exists(incZip));
                using (ZipArchive z = ZipFile.OpenRead(incZip))
                {
                    Assert.IsTrue(z.Entries.Any(e => e.FullName.Replace('\\', '/') == "version.txt"));
                    Assert.IsTrue(z.Entries.Any(e => e.FullName.Replace('\\', '/') == "Manifest/r2/vfs_manifest.bin"));
                }

                // 4. 删除旧版本自动联动清理孤儿 .pkg（且只读预估接口不删盘；不影响留存版本 r2 所需的全部包）
                string orphanPkg = Path.Combine(VFSEditorPaths.GetBuildPackagesDirectory(VFSPlatform.Windows, appVer), "orphan_deadbeefdeadbeefdeadbeefdeadbeef.pkg");
                File.WriteAllBytes(orphanPkg, new byte[1024]);

                OrphanCleanupResult orphanPreview = VFSDeploymentUtility.PreviewDeleteVersionOrphans(appVer, "r1");
                Assert.AreEqual(1, orphanPreview.DeletedPackageCount);
                Assert.AreEqual(1024UL, orphanPreview.FreedBytes);
                Assert.IsTrue(File.Exists(orphanPkg), "PreviewDeleteVersionOrphans 必须为只读扫描，不删除文件。");

                Assert.IsTrue(VFSDeploymentUtility.DeleteBuiltVersion("r1", out OrphanCleanupResult gc));
                Assert.AreEqual(1, gc.DeletedPackageCount);
                Assert.AreEqual(1024UL, gc.FreedBytes);
                Assert.IsFalse(File.Exists(orphanPkg), "删除版本时应自动同步清理孤儿 .pkg。");
                Assert.AreEqual(1, VFSDeploymentUtility.ListBuiltVersions().Count);
                foreach (VFSPackageInfo pkg in b2.Manifest.Packages)
                    Assert.IsTrue(File.Exists(VFSEditorPaths.GetBuildPackagePath(VFSPlatform.Windows, appVer, pkg.FileName)));
            }
        }

        private static string RequireTestDiskXml()
        {
            string path = VFSEditorPaths.GetDiskXmlFullPath("TestVFS.xml");
            if (!File.Exists(path))
                Assert.Fail($"缺少必需的实景测试配置文件: {path}");
            return path;
        }

        private static IDisposable CreateIsolatedBuildOutputScope(out string tempDir)
        {
            tempDir = Path.Combine(Path.GetTempPath(), "NovaVFS_BuildTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string previousOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            VFSEditorPaths.TestBuildOutputDirectoryOverride = tempDir;
            return new IsolatedBuildScope(tempDir, previousOverride);
        }

        private sealed class IsolatedBuildScope : IDisposable
        {
            private readonly string tempDir;
            private readonly string previousOverride;

            public IsolatedBuildScope(string tempDir, string previousOverride)
            {
                this.tempDir = tempDir;
                this.previousOverride = previousOverride;
            }

            public void Dispose()
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = previousOverride;
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // 忽略临时目录句柄占用
                }
            }
        }

        private static void AssertRawArtifactMatchesSource(VFSManifest manifest, string vfsPath, string unitySourcePath)
        {
            Assert.IsTrue(manifest.TryGetAssetByPath(vfsPath, rawFile: true, out VFSAssetInfo assetInfo));
            Assert.AreEqual(VFSAssetKind.RawFile, assetInfo.Kind);
            Assert.IsTrue(manifest.TryGetPackage(assetInfo.PackageName, out VFSPackageInfo pkgInfo));
            Assert.AreEqual(VFSPackageType.RawFile, pkgInfo.PackageType);

            string builtFile = VFSEditorPaths.GetBuildPackagePath(VFSPlatform.Windows, VFSEditorPaths.CurrentAppVersion, pkgInfo.FileName);
            string srcFile = Path.Combine(VFSEditorPaths.ProjectRootPath, unitySourcePath);
            CollectionAssert.AreEqual(File.ReadAllBytes(srcFile), File.ReadAllBytes(builtFile), $"RawFile 构建产物字节与源文件不一致: {vfsPath}");
        }

        private static void AssertPlannedGraphIsStrictDag(List<PlannedPackage> packages)
        {
            var pending = packages.ToDictionary(p => p.PackageName, StringComparer.OrdinalIgnoreCase);
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.Count > 0)
            {
                List<string> ready = pending.Values
                    .Where(p => p.DirectDependencies.All(completed.Contains))
                    .Select(p => p.PackageName)
                    .ToList();
                Assert.Greater(ready.Count, 0, "最终分包图存在未打破的循环依赖！");
                for (int i = 0; i < ready.Count; i++)
                {
                    completed.Add(ready[i]);
                    pending.Remove(ready[i]);
                }
            }
        }

        private static void AssertManifestPackagesClosedDag(VFSManifest manifest)
        {
            var allNames = new HashSet<string>(manifest.Packages.Select(p => p.PackageName), StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < manifest.Packages.Count; i++)
            {
                VFSPackageInfo pkg = manifest.Packages[i];
                for (int d = 0; d < pkg.Dependencies.Length; d++)
                {
                    string dep = pkg.Dependencies[d];
                    Assert.IsFalse(string.Equals(dep, pkg.PackageName, StringComparison.OrdinalIgnoreCase),
                        $"包存在自依赖: {pkg.PackageName}");
                    Assert.IsTrue(allNames.Contains(dep),
                        $"包 '{pkg.PackageName}' 依赖了清单中不存在的包 '{dep}'。");
                }
            }

            var pending = manifest.Packages.ToDictionary(p => p.PackageName, StringComparer.OrdinalIgnoreCase);
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.Count > 0)
            {
                List<string> ready = pending.Values
                    .Where(p => p.Dependencies.All(completed.Contains))
                    .Select(p => p.PackageName)
                    .ToList();
                Assert.Greater(ready.Count, 0, "最终构建清单包依赖图存在循环依赖！");
                for (int i = 0; i < ready.Count; i++)
                {
                    completed.Add(ready[i]);
                    pending.Remove(ready[i]);
                }
            }
        }
    }
}
