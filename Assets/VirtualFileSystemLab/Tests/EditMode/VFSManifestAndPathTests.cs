using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Nova.VFS.Editor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.EditMode
{
    /// <summary>
    /// 清单二进制/XML 序列化、扁平 Depth 磁盘配置、目录树重名校验与增量 Diff 单元测试。
    /// </summary>
    [Category("Daily")]
    public sealed class VFSManifestAndPathTests
    {
        [Test]
        public void BinaryManifest_RoundTrip_PreservesCaseInsensitiveLookupAndXmlReport()
        {
            var pkgShader = new VFSPackageInfo(
                VFSManifest.CustomShadersPackageName,
                VFSPackageType.AssetBundle,
                VFSUtility.ComputeMd5Hex("shader"),
                2048,
                isResident: true,
                dependencies: Array.Empty<string>());

            var pkgAsset = new VFSPackageInfo(
                "asset_1111",
                VFSPackageType.AssetBundle,
                VFSUtility.ComputeMd5Hex("asset"),
                4096,
                isResident: false,
                dependencies: new[] { VFSManifest.CustomShadersPackageName });

            var pkgRaw = new VFSPackageInfo(
                "raw_2222",
                VFSPackageType.RawFile,
                VFSUtility.ComputeMd5Hex("raw"),
                512,
                isResident: false,
                dependencies: Array.Empty<string>());

            var assets = new[]
            {
                new VFSAssetInfo("UI/Panels/Main", "1111", "Assets/UI/Main.prefab", VFSAssetKind.Asset, "asset_1111"),
                new VFSAssetInfo("Default/Main", "1111", "Assets/UI/Main.prefab", VFSAssetKind.Asset, "asset_1111"),
                new VFSAssetInfo("Data/Config", "2222", "Assets/Data/Config.bin", VFSAssetKind.RawFile, "raw_2222")
            };

            var manifest = new VFSManifest("1.2.3_release", 1700000000L, new[] { pkgShader, pkgAsset, pkgRaw }, assets);
            byte[] bin = manifest.ToBinary();
            VFSManifest decoded = VFSManifest.FromBinary(bin);

            Assert.AreEqual("1.2.3_release", decoded.Version);
            Assert.AreEqual(3, decoded.Packages.Count);
            Assert.AreEqual(3, decoded.Assets.Count);
            Assert.IsTrue(decoded.Packages[0].FileName.EndsWith(VFSPaths.PackageFileExtension, StringComparison.OrdinalIgnoreCase));

            // 不区分大小写多路径查询（多虚拟路径映射同一真实 GUID） + GUID 查询
            Assert.IsTrue(decoded.TryGetAssetByPath("ui/panels/main", out VFSAssetInfo byPath));
            Assert.AreEqual("1111", byPath.Guid);
            Assert.IsTrue(decoded.TryGetAssetByPath("default/main", out VFSAssetInfo byAliasPath));
            Assert.AreEqual("1111", byAliasPath.Guid);
            Assert.AreEqual(byPath.PackageName, byAliasPath.PackageName);
            Assert.IsTrue(decoded.TryGetAssetByGuid("1111", out VFSAssetInfo byGuid));
            Assert.AreEqual("asset_1111", byGuid.PackageName);

            // VFSAssetReference SubAsset 判等语义
            var subRefA = new VFSAssetReference<UnityEngine.Sprite>("1111", "Icon_01");
            var subRefB = new VFSAssetReference<UnityEngine.Sprite>("1111", "Icon_02");
            var subRefA2 = new VFSAssetReference<UnityEngine.Sprite>("1111", "Icon_01");
            Assert.AreEqual(subRefA, subRefA2);
            Assert.AreNotEqual(subRefA, subRefB);
            Assert.IsTrue(subRefA.HasSubAsset);

            // 依赖顺序：依赖包在前，自身在后
            List<VFSPackageInfo> deps = decoded.GetAllDependencies("asset_1111", includeSelf: true);
            Assert.AreEqual(2, deps.Count);
            Assert.AreEqual(VFSManifest.CustomShadersPackageName, deps[0].PackageName);
            Assert.AreEqual("asset_1111", deps[1].PackageName);

            // 可读 XML 报告输出
            string xml = decoded.ToXmlReport();
            Assert.IsTrue(xml.Contains("VFSManifestReport"));
            Assert.IsTrue(xml.Contains("UI/Panels/Main"));
        }

        [Test]
        public void FlatDepthDiskXml_RoundTrip_RestoresHierarchyAndMergeFlags()
        {
            var disk = new VFSTreeNode(1, VFSNodeType.Disk, "UI");
            var panels = new VFSTreeNode(2, VFSNodeType.VirtualFolder, "Panels") { MergeFolderIntoBundle = true };
            var main = new VFSTreeNode(3, VFSNodeType.Asset, "Main") { Guid = "guid_main", UnityAssetPath = "Assets/UI/Main.prefab" };
            var sub = new VFSTreeNode(4, VFSNodeType.VirtualFolder, "Popup");
            var dialog = new VFSTreeNode(5, VFSNodeType.Asset, "Dialog") { Guid = "guid_dlg", UnityAssetPath = "Assets/UI/Dialog.prefab" };
            var refFolder = new VFSTreeNode(6, VFSNodeType.ReferenceFolder, "Icons") { Guid = "guid_icons", UnityAssetPath = "Assets/UI/Icons" };
            disk.AddChild(panels);
            disk.AddChild(refFolder);
            panels.AddChild(main);
            panels.AddChild(sub);
            sub.AddChild(dialog);

            string xml = VFSDiskStore.SerializeDiskToFlatXml(disk);
            Assert.IsTrue(xml.Contains("VFSDisk"));
            Assert.IsTrue(xml.Contains("Depth=\"0\""));
            Assert.IsTrue(xml.Contains("Depth=\"1\""));
            Assert.IsTrue(xml.Contains("Depth=\"2\""));
            Assert.IsTrue(xml.Contains("Depth=\"3\""));
            // 物理资产与引用目录仅存 Guid，不写冗余 Name / Path
            Assert.IsFalse(xml.Contains("Path="));
            Assert.IsFalse(xml.Contains("Name=\"Main\""));
            Assert.IsFalse(xml.Contains("Name=\"Icons\""));
            Assert.IsTrue(xml.Contains("Guid=\"guid_main\""));
            Assert.IsTrue(xml.Contains("Guid=\"guid_icons\""));

            VFSTreeNode restored = VFSDiskStore.DeserializeDiskFromFlatXml(xml, "UI");
            Assert.IsNotNull(restored);
            Assert.AreEqual("UI", restored.Name);
            Assert.AreEqual(2, restored.Children.Count);
            Assert.AreEqual("Panels", restored.Children[0].Name);
            Assert.IsTrue(restored.Children[0].MergeFolderIntoBundle);
            Assert.AreEqual(2, restored.Children[0].Children.Count);
            Assert.AreEqual("guid_main", restored.Children[0].Children[0].Guid);
            Assert.AreEqual("guid_dlg", restored.Children[0].Children[1].Children[0].Guid);
            Assert.AreEqual("guid_icons", restored.Children[1].Guid);
        }

        [Test]
        public void TreeNode_DetectsCaseInsensitiveSiblingConflicts()
        {
            var root = new VFSTreeNode(0, VFSNodeType.Root, "Root");
            var disk = new VFSTreeNode(1, VFSNodeType.Disk, "UI");
            var a = new VFSTreeNode(2, VFSNodeType.Asset, "Main");
            var b = new VFSTreeNode(3, VFSNodeType.Asset, "main");
            root.AddChild(disk);
            disk.AddChild(a);
            disk.AddChild(b);

            int conflicts = root.ValidateTreeConflicts();
            Assert.AreEqual(2, conflicts);
            Assert.IsTrue(a.HasNameConflict);
            Assert.IsTrue(b.HasNameConflict);
            Assert.AreEqual("UI/Main", a.GetVfsPath());
        }

        [Test]
        public void DeploymentDiff_ExportsOnlyAddedOrChangedPackages()
        {
            var same = new VFSPackageInfo("pkg_a", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("v1"), 10, false, null);
            var oldB = new VFSPackageInfo("pkg_b", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("b1"), 20, false, null);
            var newB = new VFSPackageInfo("pkg_b", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("b2"), 25, false, null);
            var addedC = new VFSPackageInfo("pkg_c", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("c1"), 30, false, null);

            var baseline = new VFSManifest("1.0.0", 1, new[] { same, oldB }, Array.Empty<VFSAssetInfo>());
            var current = new VFSManifest("1.1.0", 2, new[] { same, newB, addedC }, Array.Empty<VFSAssetInfo>());

            List<VFSPackageInfo> changed = VFSDeploymentUtility.DiffChangedPackages(current, baseline);
            Assert.AreEqual(2, changed.Count);
            Assert.IsTrue(changed.Exists(p => p.PackageName == "pkg_b"));
            Assert.IsTrue(changed.Exists(p => p.PackageName == "pkg_c"));
        }

        [Test]
        public void DualTableManifest_SamePathAndGuid_ResolvesAssetAndRawIndependently()
        {
            var pkgAsset = new VFSPackageInfo("folder_ui", VFSPackageType.AssetBundle, VFSUtility.ComputeMd5Hex("ab"), 1024, false, null);
            var pkgRaw = new VFSPackageInfo("raw_png1", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("png"), 2048, false, null);

            var assets = new[]
            {
                new VFSAssetInfo("UI/Avatar", "png1", "Assets/UI/Avatar.png", VFSAssetKind.Asset, "folder_ui"),
                new VFSAssetInfo("UI/Avatar", "png1", "Assets/UI/Avatar.png", VFSAssetKind.RawFile, "raw_png1")
            };

            VFSManifest decoded = VFSManifest.FromBinary(
                new VFSManifest("1.0.0", 1700000000L, new[] { pkgAsset, pkgRaw }, assets).ToBinary());

            Assert.IsTrue(decoded.TryGetAssetByPath("ui/avatar", rawFile: false, out VFSAssetInfo abInfo));
            Assert.AreEqual(VFSAssetKind.Asset, abInfo.Kind);
            Assert.AreEqual("folder_ui", abInfo.PackageName);

            Assert.IsTrue(decoded.TryGetAssetByPath("ui/avatar", rawFile: true, out VFSAssetInfo rawInfo));
            Assert.AreEqual(VFSAssetKind.RawFile, rawInfo.Kind);
            Assert.AreEqual("raw_png1", rawInfo.PackageName);

            Assert.IsTrue(decoded.TryGetAssetByGuid("png1", rawFile: false, out VFSAssetInfo abByGuid));
            Assert.AreEqual("folder_ui", abByGuid.PackageName);
            Assert.IsTrue(decoded.TryGetAssetByGuid("png1", rawFile: true, out VFSAssetInfo rawByGuid));
            Assert.AreEqual("raw_png1", rawByGuid.PackageName);

            // 前缀路径列表自动去重，而 GetAssetsByPrefix 返回完整双条目（供预下载覆盖全部包）
            List<string> paths = decoded.GetAssetPathsByPrefix("UI");
            Assert.AreEqual(1, paths.Count);
            Assert.AreEqual("UI/Avatar", paths[0]);

            List<VFSAssetInfo> entries = decoded.GetAssetsByPrefix("UI");
            Assert.AreEqual(2, entries.Count);

            // 同路径同 Kind 仍必须报错阻断
            Assert.Throws<System.IO.InvalidDataException>(() => new VFSManifest(
                "1.0.0",
                1,
                new[] { pkgAsset },
                new[]
                {
                    new VFSAssetInfo("UI/Dup", "g1", "Assets/A.png", VFSAssetKind.Asset, "folder_ui"),
                    new VFSAssetInfo("ui/dup", "g2", "Assets/B.png", VFSAssetKind.Asset, "folder_ui")
                }));
        }

        [Test]
        public void FlatDepthDiskXml_RoundTrip_PreservesManualAndReferenceFolderSparseRawMode()
        {
            var disk = new VFSTreeNode(1, VFSNodeType.Disk, "UI");
            var manualDual = new VFSTreeNode(2, VFSNodeType.Asset, "Avatar")
            {
                Guid = "guid_avatar",
                RawMode = VFSRawMode.AssetAndRaw
            };
            var manualRawOnly = new VFSTreeNode(3, VFSNodeType.Asset, "BigJson")
            {
                Guid = "guid_json",
                RawMode = VFSRawMode.RawOnly
            };

            var refFolder = new VFSTreeNode(4, VFSNodeType.ReferenceFolder, "Tables") { Guid = "guid_tables" };
            var refNormalChild = new VFSTreeNode(5, VFSNodeType.Asset, "NormalTable")
            {
                Guid = "guid_normal",
                RawMode = VFSRawMode.Asset,
                IsFromReferenceFolder = true
            };
            var refRawChild = new VFSTreeNode(6, VFSNodeType.Asset, "HugeTable")
            {
                Guid = "guid_huge",
                RawMode = VFSRawMode.RawOnly,
                IsFromReferenceFolder = true
            };
            refFolder.AddChild(refNormalChild);
            refFolder.AddChild(refRawChild);

            disk.AddChild(manualDual);
            disk.AddChild(manualRawOnly);
            disk.AddChild(refFolder);

            string xml = VFSDiskStore.SerializeDiskToFlatXml(disk);
            Assert.IsTrue(xml.Contains("RawMode=\"AssetAndRaw\""));
            Assert.IsTrue(xml.Contains("RawMode=\"RawOnly\""));
            // ReferenceFolder 默认态子文件绝不写入 XML，仅稀疏持久化非默认 RawMode 子文件
            Assert.IsFalse(xml.Contains("guid_normal"));
            Assert.IsTrue(xml.Contains("guid_huge"));

            VFSTreeNode restored = VFSDiskStore.DeserializeDiskFromFlatXml(xml, "UI");
            Assert.AreEqual(VFSRawMode.AssetAndRaw, restored.Children[0].RawMode);
            Assert.AreEqual(VFSRawMode.RawOnly, restored.Children[1].RawMode);
            Assert.AreEqual(1, restored.Children[2].Children.Count);
            Assert.AreEqual("guid_huge", restored.Children[2].Children[0].Guid);
            Assert.AreEqual(VFSRawMode.RawOnly, restored.Children[2].Children[0].RawMode);
            Assert.IsTrue(restored.Children[2].Children[0].IsFromReferenceFolder);
        }

        [Test]
        public void VersionAndAppVersion_ParsingAndManifestHeaderRoundTrip()
        {
            // 1. 底座版本原样保留业务自定义格式（不做 Major.Minor 截断）
            Assert.AreEqual("1.0.3", VFSVersion.NormalizeAppVersion("1.0.3"));
            Assert.AreEqual("1.2", VFSVersion.NormalizeAppVersion("1.2"));
            Assert.AreEqual("v2_beta", VFSVersion.NormalizeAppVersion("v2_beta"));
            Assert.AreEqual("2026.1-rc1", VFSVersion.NormalizeAppVersion("2026.1-rc1"));
            Assert.AreEqual("1.0.0", VFSVersion.NormalizeAppVersion(""));

            // 2. 安全版本标识符校验
            Assert.IsTrue(VFSVersion.TryParse("1.0.1", out _));
            Assert.IsTrue(VFSVersion.TryParse("20261219_153000", out _));
            Assert.IsTrue(VFSVersion.TryParse("hotfix_01", out _));
            Assert.IsFalse(VFSVersion.TryParse("", out _));
            Assert.IsFalse(VFSVersion.TryParse("../escape", out _));
            Assert.IsFalse(VFSVersion.TryParse("a/b", out _));
            Assert.IsFalse(VFSVersion.TryParse("1.0.", out _));

            // 3. Manifest 二进制往返完整保留自定义 AppVersion，XML 报告记录 ResVersion 与可读 BuildTime
            var manifest = new VFSManifest("res_05", 1766129783L, Array.Empty<VFSPackageInfo>(), Array.Empty<VFSAssetInfo>(), appVersion: "1.0.9");
            VFSManifest decoded = VFSManifest.FromBinary(manifest.ToBinary());
            Assert.AreEqual("1.0.9", decoded.AppVersion);
            Assert.AreEqual("res_05", decoded.Version);

            string xml = decoded.ToXmlReport();
            Assert.IsTrue(xml.Contains("AppVersion=\"1.0.9\""));
            Assert.IsTrue(xml.Contains("ResVersion=\"res_05\""));
            Assert.IsTrue(xml.Contains("BuildTime=\""));
            Assert.IsFalse(xml.Contains("BuildUtc="));
        }

        [Test]
        public void DeploymentUtility_DeleteBuiltVersion_AbortsOrphanCleanupWhenAnotherManifestIsUnreadable()
        {
            // P0-1 回归：存在 v1 与 v2，v2 清单损坏或被独占锁定时删除 v1，必须 Fail-Closed 跳过孤儿 .pkg 删除，绝不误删 v2 独占/共享包。
            string tempRepo = Path.Combine(Path.GetTempPath(), "NovaVFS_FailClosedTest_" + Guid.NewGuid().ToString("N"));
            string prevOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            VFSEditorPaths.TestBuildOutputDirectoryOverride = tempRepo;

            try
            {
                string pkgDir = Path.Combine(tempRepo, VFSPaths.PackagesFolderName);
                Directory.CreateDirectory(pkgDir);

                var sharedPkg = new VFSPackageInfo("pkg_shared", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("shared"), 16, false, null);
                var v1OnlyPkg = new VFSPackageInfo("pkg_v1", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("v1"), 16, false, null);
                var v2OnlyPkg = new VFSPackageInfo("pkg_v2", VFSPackageType.RawFile, VFSUtility.ComputeMd5Hex("v2"), 16, false, null);

                string sharedPath = Path.Combine(pkgDir, sharedPkg.FileName);
                string v1OnlyPath = Path.Combine(pkgDir, v1OnlyPkg.FileName);
                string v2OnlyPath = Path.Combine(pkgDir, v2OnlyPkg.FileName);
                File.WriteAllBytes(sharedPath, new byte[16]);
                File.WriteAllBytes(v1OnlyPath, new byte[16]);
                File.WriteAllBytes(v2OnlyPath, new byte[16]);

                void WriteArchiveManifest(string resVer, params VFSPackageInfo[] pkgs)
                {
                    string dir = Path.Combine(tempRepo, VFSPaths.ManifestFolderName, resVer);
                    Directory.CreateDirectory(dir);
                    byte[] bin = new VFSManifest(resVer, 1700000000L, pkgs, Array.Empty<VFSAssetInfo>()).ToBinary();
                    File.WriteAllBytes(Path.Combine(dir, VFSPaths.ManifestBinaryFileName), bin);
                    File.WriteAllText(Path.Combine(dir, VFSPaths.ManifestHashFileName), VFSUtility.ComputeMd5Hex(bin), new UTF8Encoding(false));
                }

                WriteArchiveManifest("v1", sharedPkg, v1OnlyPkg);
                WriteArchiveManifest("v2", sharedPkg, v2OnlyPkg);
                File.WriteAllText(Path.Combine(tempRepo, VFSPaths.VersionFileName), "v2", new UTF8Encoding(false));

                // 破坏 v2 的二进制清单（模拟损坏或格式不兼容）
                string v2BinPath = Path.Combine(tempRepo, VFSPaths.ManifestFolderName, "v2", VFSPaths.ManifestBinaryFileName);
                File.WriteAllBytes(v2BinPath, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 });

                // 1. 预估阶段即应识别不可读清单并跳过孤儿统计
                OrphanCleanupResult preview = VFSDeploymentUtility.PreviewDeleteVersionOrphans(VFSEditorPaths.CurrentAppVersion, "v1");
                Assert.IsTrue(preview.SkippedDueToUnreadableManifests, "存在不可读历史清单时预览必须标记跳过孤儿清理。");
                Assert.AreEqual(0, preview.DeletedPackageCount);

                // 2. 实际删除 v1 时必须 Fail-Closed：删除 v1 清单，但绝不误删 v2 独占包和共享包
                LogAssert.Expect(LogType.Error, new Regex(@"已中止孤儿 \.pkg 回收"));
                bool deleted = VFSDeploymentUtility.DeleteBuiltVersion("v1", out OrphanCleanupResult cleaned);
                Assert.IsTrue(deleted);
                Assert.IsTrue(cleaned.SkippedDueToUnreadableManifests, "实际删除必须因 v2 清单不可读而中止孤儿 .pkg 清理。");
                Assert.AreEqual(0, cleaned.DeletedPackageCount);

                Assert.IsFalse(Directory.Exists(Path.Combine(tempRepo, VFSPaths.ManifestFolderName, "v1")));
                Assert.IsTrue(File.Exists(v2OnlyPath), "Fail-Closed 保护：绝不能误删 v2 独占包。");
                Assert.IsTrue(File.Exists(sharedPath), "Fail-Closed 保护：绝不能误删共享包。");
                Assert.IsTrue(File.Exists(v1OnlyPath), "Fail-Closed 保护：任一清单不可读时应保留全部 .pkg 待人工修复。");
            }
            finally
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = prevOverride;
                try
                {
                    if (Directory.Exists(tempRepo))
                        Directory.Delete(tempRepo, recursive: true);
                }
                catch
                {
                }
            }
        }

        [Test]
        public void BinaryManifest_IsDeterministicAcrossBuildTimes()
        {
            // 同内容跨时间构建产出确定性二进制字节与 MD5，构建时间与机器码仅记录在可读 XML 报告中。
            var pkg = new VFSPackageInfo("pkg_a", VFSPackageType.AssetBundle, VFSUtility.ComputeMd5Hex("data"), 1024, false, new[] { "dep_a", "dep_b" });
            var asset = new VFSAssetInfo("UI/Main", "guid_1", "Assets/UI/Main.prefab", VFSAssetKind.Asset, "pkg_a");

            var m1 = new VFSManifest("1.0.0", 1700000000L, new[] { pkg }, new[] { asset }, appVersion: "2.0.0");
            var m2 = new VFSManifest("1.0.0", 1800000999L, new[] { pkg }, new[] { asset }, appVersion: "2.0.0");

            byte[] bin1 = m1.ToBinary();
            byte[] bin2 = m2.ToBinary();
            CollectionAssert.AreEqual(bin1, bin2, "同内容跨时间构建的二进制清单字节必须完全一致。");
            Assert.AreEqual(VFSUtility.ComputeMd5Hex(bin1), VFSUtility.ComputeMd5Hex(bin2));

            VFSManifest decoded = VFSManifest.FromBinary(bin1);
            Assert.AreEqual(0L, decoded.BuildTimestampUtc);
            Assert.AreEqual("2.0.0", decoded.AppVersion);
            Assert.AreEqual("1.0.0", decoded.Version);

            string xml1 = m1.ToXmlReport("MACHINE_A");
            string xml2 = m2.ToXmlReport("MACHINE_B");
            Assert.IsTrue(xml1.Contains("encoding=\"utf-8\""), "XML 报告声明编码应为 utf-8，与落盘文件编码一致。");
            Assert.IsTrue(xml1.Contains("BuildMachineId=\"MACHINE_A\""));
            Assert.IsTrue(xml2.Contains("BuildMachineId=\"MACHINE_B\""));
            Assert.AreNotEqual(xml1, xml2, "XML 报告应记录各自的构建时间与机器码。");
        }

        [Test]
        public void DeploymentUtility_ResolvesBuildTimeFromXmlReportOrBinMtime_AndSyncLinkXmlIsIdempotent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "NovaVFS_P2_9_Test_" + Guid.NewGuid().ToString("N"));
            string prevOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            VFSEditorPaths.TestBuildOutputDirectoryOverride = tempDir;

            try
            {
                // 1. 有 XML 报告时从 XML 头部 BuildTime 解析构建时间
                long expectedUtc = new DateTimeOffset(new DateTime(2026, 12, 19, 15, 30, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
                var m = new VFSManifest("r_xml_time", expectedUtc, Array.Empty<VFSPackageInfo>(), Array.Empty<VFSAssetInfo>(), appVersion: "1.0.0");
                string verDir = Path.Combine(tempDir, VFSPaths.ManifestFolderName, "r_xml_time");
                Directory.CreateDirectory(verDir);
                byte[] bin = m.ToBinary();
                string binPath = Path.Combine(verDir, VFSPaths.ManifestBinaryFileName);
                string xmlPath = Path.Combine(verDir, VFSPaths.ManifestXmlReportFileName);
                File.WriteAllBytes(binPath, bin);
                File.WriteAllText(Path.Combine(verDir, VFSPaths.ManifestHashFileName), VFSUtility.ComputeMd5Hex(bin), new UTF8Encoding(false));
                File.WriteAllText(xmlPath, m.ToXmlReport("BUILD_CI"), new UTF8Encoding(false));

                List<VFSBuiltVersionInfo> versions = VFSDeploymentUtility.ListBuiltVersions("1.0.0");
                Assert.AreEqual(1, versions.Count);
                Assert.AreEqual(expectedUtc, versions[0].BuildTimestampUtc, "历史列表应优先从 vfs_manifest_report.xml 解析准确构建时间。");

                // 2. 删除 XML 报告后，直接兜底使用 .bin 文件修改时间
                File.Delete(xmlPath);
                DateTime fallbackMtimeUtc = new DateTime(2026, 12, 20, 8, 15, 30, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(binPath, fallbackMtimeUtc);
                List<VFSBuiltVersionInfo> fallbackVersions = VFSDeploymentUtility.ListBuiltVersions("1.0.0");
                Assert.AreEqual(1, fallbackVersions.Count);
                Assert.AreEqual(
                    new DateTimeOffset(fallbackMtimeUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
                    fallbackVersions[0].BuildTimestampUtc,
                    "XML 报告缺失时应直接兜底使用 vfs_manifest.bin 的修改时间。");

                // 3. 验证 SyncGeneratedLinkXmlToAssets 仅在内容变化时写盘
                string srcCache = Path.Combine(tempDir, "cache");
                Directory.CreateDirectory(srcCache);
                string dstLink = Path.Combine(tempDir, "AssetsOut", "link.xml");
                File.WriteAllText(Path.Combine(srcCache, "link.xml"), "<linker><assembly fullname=\"Test\" preserve=\"all\"/></linker>", new UTF8Encoding(false));

                Assert.IsTrue(VFSBuildPipeline.SyncGeneratedLinkXmlToAssets(srcCache, dstLink), "首次同步应写出 link.xml 并返回 true。");
                Assert.IsTrue(File.Exists(dstLink));
                Assert.IsFalse(VFSBuildPipeline.SyncGeneratedLinkXmlToAssets(srcCache, dstLink), "内容未变化时重复同步应返回 false，避免脏变更。");

                File.WriteAllText(Path.Combine(srcCache, "link.xml"), "<linker><assembly fullname=\"Test2\" preserve=\"all\"/></linker>", new UTF8Encoding(false));
                Assert.IsTrue(VFSBuildPipeline.SyncGeneratedLinkXmlToAssets(srcCache, dstLink), "内容变化后同步应更新文件并返回 true。");
                Assert.IsTrue(File.ReadAllText(dstLink, Encoding.UTF8).Contains("Test2"));
            }
            finally
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = prevOverride;
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                }
            }
        }

        [Test]
        public void BuildPipeline_SetGroupingOptions_CachesStaticOptionsAndResetsOnNull()
        {
            VFSGroupingOptions original = VFSBuildPipeline.GetGroupingOptions();
            try
            {
                Assert.IsNotNull(original);
                Assert.AreEqual(2UL * 1024UL * 1024UL, original.LargeSharedAssetThresholdBytes);
                Assert.AreEqual(512UL * 1024UL, original.TinyLeafBucketThresholdBytes);
                Assert.AreEqual(8, original.TinyLeafBucketCount);

                var custom = new VFSGroupingOptions
                {
                    LargeSharedAssetThresholdBytes = 4UL * 1024UL * 1024UL,
                    TinyLeafBucketThresholdBytes = 256UL * 1024UL,
                    TinyLeafBucketCount = 4
                };
                VFSBuildPipeline.SetGroupingOptions(custom);
                Assert.AreSame(custom, VFSBuildPipeline.GetGroupingOptions(), "SetGroupingOptions 应更新静态缓存对象。");

                VFSBuildPipeline.SetGroupingOptions(null);
                VFSGroupingOptions reset = VFSBuildPipeline.GetGroupingOptions();
                Assert.IsNotNull(reset);
                Assert.AreEqual(2UL * 1024UL * 1024UL, reset.LargeSharedAssetThresholdBytes);
                Assert.AreEqual(512UL * 1024UL, reset.TinyLeafBucketThresholdBytes);
                Assert.AreEqual(8, reset.TinyLeafBucketCount);
                Assert.AreEqual(64UL * 1024UL * 1024UL, reset.SceneExclusiveSplitThresholdBytes);
                Assert.AreEqual(16UL * 1024UL * 1024UL, reset.SceneExclusiveLargeAssetThresholdBytes);
                Assert.AreEqual(2UL * 1024UL * 1024UL, reset.SceneExclusiveMinDirBytes);
                Assert.AreEqual(128UL * 1024UL * 1024UL, reset.SceneExclusiveMaxDirBytes);
                Assert.AreEqual(8, reset.SceneExclusiveLargeDirBucketCount);
            }
            finally
            {
                VFSBuildPipeline.SetGroupingOptions(original);
            }
        }

        [Test]
        public void DiskStore_IsAnyAssetPathRelevant_FiltersUnrelatedPaths()
        {
            VFSTreeNode root = VFSDiskStore.Root;
            Assert.IsNotNull(root);

            Assert.IsFalse(
                VFSDiskStore.IsAnyAssetPathRelevant(new[] { "Assets/__Unrelated_NoSuchFolder__/RandomScript.cs" }),
                "完全不在 VFS 树及引用目录下的资产变更应被直接过滤跳过。");

            VFSTreeNode trackedLeaf = FindFirstNode(root, n => n.IsLeafAsset && !string.IsNullOrEmpty(n.UnityAssetPath));
            if (trackedLeaf != null)
            {
                Assert.IsTrue(
                    VFSDiskStore.IsAnyAssetPathRelevant(new[] { trackedLeaf.UnityAssetPath }),
                    "已登记在 VFS 树中的资产路径变更必须触发同步。");
            }

            VFSTreeNode refFolder = FindFirstNode(root, n => n.NodeType == VFSNodeType.ReferenceFolder && !string.IsNullOrEmpty(n.UnityAssetPath));
            if (refFolder != null)
            {
                string childProbe = refFolder.UnityAssetPath.TrimEnd('/') + "/__NewChildProbe__.prefab";
                Assert.IsTrue(
                    VFSDiskStore.IsAnyAssetPathRelevant(new[] { childProbe }),
                    "ReferenceFolder 物理目录下的新增/变更资产必须触发同步。");

                int lastSlash = refFolder.UnityAssetPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    string ancestorDir = refFolder.UnityAssetPath.Substring(0, lastSlash);
                    Assert.IsTrue(
                        VFSDiskStore.IsAnyAssetPathRelevant(new[] { ancestorDir }),
                        "ReferenceFolder 的祖先目录移动/改名必须触发同步。");
                }
            }
        }

        private static VFSTreeNode FindFirstNode(VFSTreeNode node, Func<VFSTreeNode, bool> predicate)
        {
            if (node == null)
                return null;
            if (predicate(node))
                return node;
            for (int i = 0; i < node.Children.Count; i++)
            {
                VFSTreeNode found = FindFirstNode(node.Children[i], predicate);
                if (found != null)
                    return found;
            }
            return null;
        }

        [Test]
        public void AssetReference_EqualsAndHashCode_DistinguishAssetSceneAndRawKinds()
        {
            const string sharedGuid = "abcdef0123456789abcdef0123456789";

            var baseAssetRef = new VFSAssetReference(sharedGuid);
            var typedAssetRef = new VFSAssetReference<UnityEngine.TextAsset>(sharedGuid);
            var rawRef = new VFSRawReference(sharedGuid);
            var sceneRef = new VFSSceneReference(sharedGuid);

            Assert.IsTrue(baseAssetRef.Equals(typedAssetRef), "同 GUID 的非泛型与泛型普通资产引用应相等。");
            Assert.AreEqual(baseAssetRef.GetHashCode(), typedAssetRef.GetHashCode());

            Assert.IsFalse(typedAssetRef.Equals(rawRef), "同 GUID 的 Asset 引用与 Raw 引用不应判定为相等。");
            Assert.IsFalse(typedAssetRef.Equals(sceneRef), "同 GUID 的 Asset 引用与 Scene 引用不应判定为相等。");
            Assert.IsFalse(rawRef.Equals(sceneRef), "同 GUID 的 Raw 引用与 Scene 引用不应判定为相等。");

            var set = new HashSet<VFSAssetReference> { typedAssetRef, rawRef, sceneRef, baseAssetRef };
            Assert.AreEqual(3, set.Count, "混合放入 HashSet 时应同时保留 Asset、Raw、Scene 三种不同引用，且去重同种类重复项。");
        }

        [Test]
        public void DiskStore_LoadAll_SynchronizesOpenVfsBrowserRoot()
        {
            VFSBrowser browser = UnityEngine.ScriptableObject.CreateInstance<VFSBrowser>();
            try
            {
                System.Reflection.PropertyInfo rootProp = typeof(VFSBrowser).GetProperty(
                    "CurrentTreeRoot",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.IsNotNull(rootProp);

                var initialRoot = rootProp.GetValue(browser) as VFSTreeNode;
                Assert.IsNotNull(initialRoot);
                Assert.AreSame(VFSDiskStore.Root, initialRoot);

                VFSTreeNode reloadedRoot = VFSDiskStore.LoadAll();
                Assert.AreNotSame(initialRoot, reloadedRoot);
                Assert.AreSame(
                    reloadedRoot,
                    rootProp.GetValue(browser) as VFSTreeNode,
                    "外部调用 VFSDiskStore.LoadAll() 重建树后，已打开的 VFSBrowser 必须同步切换到新 Root，避免后续删除/编辑操作与缓存树引用分裂。");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(browser);
            }
        }

        [Test]
        public void EditorPaths_MapsBuildTargetToExplicitPlatformDirectory()
        {
            Assert.AreEqual(VFSPlatform.Windows, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.StandaloneWindows64));
            Assert.AreEqual(VFSPlatform.Android, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.Android));
            Assert.AreEqual(VFSPlatform.iOS, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.iOS));
            Assert.AreEqual(VFSPlatform.WebGL, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.WebGL));
            Assert.AreEqual(VFSPlatform.macOS, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.StandaloneOSX));
            Assert.AreEqual(VFSPlatform.Linux, VFSEditorPaths.MapBuildTargetToPlatform(UnityEditor.BuildTarget.StandaloneLinux64));

            string prevOverride = VFSEditorPaths.TestBuildOutputDirectoryOverride;
            VFSEditorPaths.TestBuildOutputDirectoryOverride = null;
            try
            {
                string androidOut = VFSEditorPaths.GetBuildOutputDirectory(VFSPlatform.Android, "2.3.4").Replace('\\', '/');
                string androidCache = VFSEditorPaths.GetBuildBundleCacheDirectory(VFSPlatform.Android).Replace('\\', '/');
                Assert.IsTrue(androidOut.EndsWith("/VFSBuild/Android/2.3.4", StringComparison.OrdinalIgnoreCase), androidOut);
                Assert.IsTrue(androidCache.EndsWith("/VFSBuild/_BundleCache/Android", StringComparison.OrdinalIgnoreCase), androidCache);
            }
            finally
            {
                VFSEditorPaths.TestBuildOutputDirectoryOverride = prevOverride;
            }
        }
    }
}
