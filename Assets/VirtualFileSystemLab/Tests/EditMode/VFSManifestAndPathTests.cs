using System;
using System.Collections.Generic;
using NUnit.Framework;
using Nova.VFS.Editor;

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
    }
}
