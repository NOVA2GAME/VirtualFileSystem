using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Nova.VFS.Editor;

namespace Nova.VFS.Tests.EditMode
{
    /// <summary>
    /// 针对 V2 默认分包策略（S-A 增强版 + 两级防抖收敛 + GUID 确定性哈希分桶 + DAG 破环）的完备单元测试。
    /// </summary>
    [Category("Daily")]
    public sealed class VFSBundleGrouperTests
    {

        [Test]
        public void ExplicitAssets_IsolatesSceneAndRaw_UnifiesCustomShaders_SupportsFolderMerge()
        {
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            var shader = AddNode(graph, "g_shader", "Assets/Shaders/Custom.shader", VFSBuildAssetCategory.CustomShader, 1024);
            var scene = AddExplicit(graph, "g_scene", "Assets/Scenes/Battle.unity", VFSBuildAssetCategory.Scene, 50000, "Scenes/Battle", mergedFolder: "Scenes");
            var raw = AddExplicit(graph, "g_raw", "Assets/Data/Table.bin", VFSBuildAssetCategory.RawFile, 4096, "Data/Table", mergedFolder: "Data");
            var icon1 = AddExplicit(graph, "g_i1", "Assets/UI/Icons/A.png", VFSBuildAssetCategory.Asset, 2000, "UI/Icons/A", mergedFolder: "UI/Icons");
            var icon2 = AddExplicit(graph, "g_i2", "Assets/UI/Icons/B.png", VFSBuildAssetCategory.Asset, 2000, "UI/Icons/B", mergedFolder: "UI/Icons");
            var hero = AddExplicit(graph, "g_hero", "Assets/Chars/Hero.prefab", VFSBuildAssetCategory.Asset, 80000, "Chars/Hero");

            hero.DirectDependencies.Add(shader.Guid);
            scene.DirectDependencies.Add(shader.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            // 1. Shader 统一进入常驻公共包
            PlannedPackage shaderPkg = plan.Packages.First(p => p.PackageName == VFSManifest.CustomShadersPackageName);
            Assert.IsTrue(shaderPkg.IsResident);
            Assert.AreEqual(1, shaderPkg.Assets.Count);

            // 2. Scene 与 Raw 严格独立，不受目录合包污染
            PlannedPackage scenePkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == scene.Guid));
            Assert.AreEqual(VFSPackageType.SceneBundle, scenePkg.PackageType);
            Assert.AreEqual(1, scenePkg.Assets.Count);

            PlannedPackage rawPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == raw.Guid));
            Assert.AreEqual(VFSPackageType.RawFile, rawPkg.PackageType);
            Assert.AreEqual(1, rawPkg.Assets.Count);

            // 3. 开启整目录合包的 UI/Icons 合为同一个包
            PlannedPackage icon1Pkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == icon1.Guid));
            PlannedPackage icon2Pkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == icon2.Guid));
            Assert.AreSame(icon1Pkg, icon2Pkg);
        }

        [Test]
        public void SharedLargeAsset_IsIsolatedByGuid_AndAddingThirdReferrerCausesZeroNameDrift()
        {
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            var bigFont = AddNode(graph, "guid_font_001", "Assets/Common/Fonts/Main.otf", VFSBuildAssetCategory.Asset, 5UL * 1024UL * 1024UL);
            var uiA = AddExplicit(graph, "g_uia", "Assets/UI/A.prefab", VFSBuildAssetCategory.Asset, 10000, "UI/A");
            var uiB = AddExplicit(graph, "g_uib", "Assets/UI/B.prefab", VFSBuildAssetCategory.Asset, 10000, "UI/B");
            uiA.DirectDependencies.Add(bigFont.Guid);
            uiB.DirectDependencies.Add(bigFont.Guid);

            VFSGroupingResult plan1 = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());
            string pkgNameBefore = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == bigFont.Guid)).PackageName;

            // 新增第三个引用者 UI/C，共享包名必须完全不变（零热更抖动）
            var uiC = AddExplicit(graph, "g_uic", "Assets/UI/C.prefab", VFSBuildAssetCategory.Asset, 10000, "UI/C");
            uiC.DirectDependencies.Add(bigFont.Guid);

            VFSGroupingResult plan2 = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());
            string pkgNameAfter = plan2.Packages.First(p => p.Assets.Any(a => a.Guid == bigFont.Guid)).PackageName;

            Assert.AreEqual(pkgNameBefore, pkgNameAfter);
            Assert.IsTrue(pkgNameAfter.StartsWith("shared_large_", StringComparison.OrdinalIgnoreCase));
        }

        [Test]
        public void TinyLeafSharedAsset_UsesGuidHashBucket_ZeroJumpOnRename_AndNeverBucketsNonLeafMaterialDraggingBigTexture()
        {
            var options = new VFSGroupingOptions
            {
                LargeSharedAssetThresholdBytes = 2UL * 1024UL * 1024UL,
                TinyLeafBucketThresholdBytes = 512UL * 1024UL,
                TinyLeafBucketCount = 8
            };

            // 1. 构造一个纯叶子极小共享图 + 一个虽小(2KB)但引用了 16MB 大贴图的共享材质
            VFSGroupingResult RunWithLeafPath(string leafUnityPath)
            {
                var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

                var leafIcon = AddNode(graph, "guid_leaf_icon_99", leafUnityPath, VFSBuildAssetCategory.Asset, 4096);
                var bigBossTex = AddNode(graph, "guid_boss_4k", "Assets/Boss/Tex/Boss4K.png", VFSBuildAssetCategory.Asset, 16UL * 1024UL * 1024UL);
                var tinyMat = AddNode(graph, "guid_boss_mat", "Assets/Boss/Mat/Boss.mat", VFSBuildAssetCategory.Asset, 2048);
                tinyMat.DirectDependencies.Add(bigBossTex.Guid);

                var p1 = AddExplicit(graph, "g_p1", "Assets/P1.prefab", VFSBuildAssetCategory.Asset, 8000, "G/P1");
                var p2 = AddExplicit(graph, "g_p2", "Assets/P2.prefab", VFSBuildAssetCategory.Asset, 8000, "G/P2");
                p1.DirectDependencies.Add(leafIcon.Guid);
                p2.DirectDependencies.Add(leafIcon.Guid);
                p1.DirectDependencies.Add(tinyMat.Guid);
                p2.DirectDependencies.Add(tinyMat.Guid);

                return VFSBundleGrouper.BuildPlan(graph, options);
            }

            VFSGroupingResult beforeMove = RunWithLeafPath("Assets/Icons/OldDir/Ok.png");
            VFSGroupingResult afterMove = RunWithLeafPath("Assets/Common/MovedDir/OkRenamed.png");

            PlannedPackage leafPkgBefore = beforeMove.Packages.First(p => p.Assets.Any(a => a.Guid == "guid_leaf_icon_99"));
            PlannedPackage leafPkgAfter = afterMove.Packages.First(p => p.Assets.Any(a => a.Guid == "guid_leaf_icon_99"));

            // 纯叶子极小资产进入固定 GUID 哈希桶，且移动/重命名物理文件后零跳桶！
            Assert.IsTrue(leafPkgBefore.PackageName.StartsWith("vfs_shared_tiny_", StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(leafPkgBefore.PackageName, leafPkgAfter.PackageName);

            // 关键防坑断言：2KB 材质因为依赖 16MB 大贴图，绝对不能混入 vfs_shared_tiny_* 叶子桶！
            PlannedPackage matPkg = beforeMove.Packages.First(p => p.Assets.Any(a => a.Guid == "guid_boss_mat"));
            Assert.IsFalse(matPkg.PackageName.StartsWith("vfs_shared_tiny_", StringComparison.OrdinalIgnoreCase));
        }

        [Test]
        public void MutualDirectoryDependency_IsAutomaticallyBrokenIntoAcyclicDag()
        {
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            // DirA 含 a1(依赖 b2), a2；DirB 含 b1(依赖 a2), b2 -> 目录聚合后自然形成 DirA <-> DirB 双向环
            var a1 = AddNode(graph, "g_a1", "Assets/ModA/Sub/a1.mat", VFSBuildAssetCategory.Asset, 200UL * 1024UL);
            var a2 = AddNode(graph, "g_a2", "Assets/ModA/Sub/a2.png", VFSBuildAssetCategory.Asset, 200UL * 1024UL);
            var b1 = AddNode(graph, "g_b1", "Assets/ModB/Sub/b1.mat", VFSBuildAssetCategory.Asset, 200UL * 1024UL);
            var b2 = AddNode(graph, "g_b2", "Assets/ModB/Sub/b2.png", VFSBuildAssetCategory.Asset, 200UL * 1024UL);
            a1.DirectDependencies.Add(b2.Guid);
            b1.DirectDependencies.Add(a2.Guid);

            var r1 = AddExplicit(graph, "g_r1", "Assets/R1.prefab", VFSBuildAssetCategory.Asset, 5000, "G/R1");
            var r2 = AddExplicit(graph, "g_r2", "Assets/R2.prefab", VFSBuildAssetCategory.Asset, 5000, "G/R2");
            foreach (string sharedGuid in new[] { a1.Guid, a2.Guid, b1.Guid, b2.Guid })
            {
                r1.DirectDependencies.Add(sharedGuid);
                r2.DirectDependencies.Add(sharedGuid);
            }

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.GreaterOrEqual(plan.BrokenCycleCount, 1);
            Assert.IsFalse(HasAnyCycle(plan.Packages), "破环后所有输出包必须构成严格无环 DAG！");
        }

        [Test]
        public void SameGuidPlacedAtMultipleVfsPaths_PacksOnceAndMapsAllPaths()
        {
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            VFSBuildAssetNode coin = AddExplicit(graph, "guid_coin", "Assets/Common/Coin.png", VFSBuildAssetCategory.Asset, 4096, "DiskA/UI/Coin", mergedFolder: "DiskA/UI");
            coin.AddExplicitPlacement("DiskB/Shop/Coin", mergedFolderVfsPath: null);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            // 物理上仅打 1 个包（零冗余），且两处路径在清单中全部保留并指向同一包
            Assert.AreEqual(1, plan.Packages.Count);
            Assert.AreEqual("asset_guid_coin", plan.Packages[0].PackageName);
            Assert.AreEqual(2, plan.ExplicitAssets.Count);
            Assert.IsTrue(plan.ExplicitAssets.Any(a => a.VfsPath == "DiskA/UI/Coin" && a.PackageName == "asset_guid_coin"));
            Assert.IsTrue(plan.ExplicitAssets.Any(a => a.VfsPath == "DiskB/Shop/Coin" && a.PackageName == "asset_guid_coin"));
        }

        [Test]
        public void ExplicitDependencyChain_DoesNotFalselySplitExclusiveImplicitAsset_AndTracksInlinedBytes()
        {
            // Hero (显式) -> Weapon (显式) -> WeaponTex (仅 Weapon 独占的隐式依赖)
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var tex = AddNode(graph, "g_wtex", "Assets/Weapon/WeaponTex.png", VFSBuildAssetCategory.Asset, 4UL * 1024UL * 1024UL);
            var weapon = AddExplicit(graph, "g_weapon", "Assets/Weapon/Sword.prefab", VFSBuildAssetCategory.Asset, 10000, "Chars/Sword");
            var hero = AddExplicit(graph, "g_hero", "Assets/Chars/Hero.prefab", VFSBuildAssetCategory.Asset, 20000, "Chars/Hero");
            weapon.DirectDependencies.Add(tex.Guid);
            hero.DirectDependencies.Add(weapon.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            // 应仅产出 Hero 与 Weapon 2 个包，WeaponTex 内联进 Weapon 包而非被误拆成共享包
            Assert.AreEqual(2, plan.Packages.Count);
            PlannedPackage weaponPkg = plan.Packages.First(p => p.PackageName == "asset_g_weapon");
            Assert.AreEqual(1, weaponPkg.InlinedImplicitAssets.Count);
            Assert.AreEqual("g_wtex", weaponPkg.InlinedImplicitAssets[0].Guid);
            Assert.AreEqual(10000UL + 4UL * 1024UL * 1024UL, weaponPkg.EstimatedSourceBytes);
        }

        [Test]
        public void TrueAssetLevelCycle_PrefabAAndPrefabB_MergedIntoSingleBundle()
        {
            // PrefabA <-> PrefabB 真实资产级互相引用 -> 自动合并到同一个包，且无环
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var prefabA = AddExplicit(graph, "g_pa", "Assets/UI/A.prefab", VFSBuildAssetCategory.Asset, 8000, "UI/A");
            var prefabB = AddExplicit(graph, "g_pb", "Assets/UI/B.prefab", VFSBuildAssetCategory.Asset, 9000, "UI/B");
            prefabA.DirectDependencies.Add(prefabB.Guid);
            prefabB.DirectDependencies.Add(prefabA.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.AreEqual(1, plan.MergedAssetCycleCount);
            Assert.AreEqual(1, plan.Packages.Count);
            Assert.AreEqual(2, plan.Packages[0].Assets.Count);
            Assert.IsFalse(HasAnyCycle(plan.Packages));
            Assert.AreEqual(2, plan.ExplicitAssets.Count);
            Assert.AreEqual(plan.ExplicitAssets[0].PackageName, plan.ExplicitAssets[1].PackageName);
        }

        [Test]
        public void NonLeafSmallDirectories_UnderSameArtRoot_NeverMergeAcrossSubfolders()
        {
            // Assets/Art/Boss/Boss.mat (2KB -> 16MB Boss4K) 与 Assets/Art/UI/Btn.mat (2KB -> 4MB UIAtlas)
            // 即使都在 Assets/Art 下且自身极小，因不再盲目向上归并父目录，必须保持各自物理目录独立，避免 UI 拖入 Boss 大图
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var bossTex = AddNode(graph, "g_btex", "Assets/Art/Boss/Boss4K.png", VFSBuildAssetCategory.Asset, 16UL * 1024UL * 1024UL);
            var bossMat = AddNode(graph, "g_bmat", "Assets/Art/Boss/Boss.mat", VFSBuildAssetCategory.Asset, 2048);
            bossMat.DirectDependencies.Add(bossTex.Guid);

            var uiTex = AddNode(graph, "g_utex", "Assets/Art/UI/UIAtlas.png", VFSBuildAssetCategory.Asset, 4UL * 1024UL * 1024UL);
            var uiMat = AddNode(graph, "g_umat", "Assets/Art/UI/Btn.mat", VFSBuildAssetCategory.Asset, 2048);
            uiMat.DirectDependencies.Add(uiTex.Guid);

            var b1 = AddExplicit(graph, "g_b1", "Assets/B1.prefab", VFSBuildAssetCategory.Asset, 5000, "Boss/B1");
            var b2 = AddExplicit(graph, "g_b2", "Assets/B2.prefab", VFSBuildAssetCategory.Asset, 5000, "Boss/B2");
            b1.DirectDependencies.Add(bossMat.Guid);
            b2.DirectDependencies.Add(bossMat.Guid);

            var u1 = AddExplicit(graph, "g_u1", "Assets/U1.prefab", VFSBuildAssetCategory.Asset, 5000, "UI/U1");
            var u2 = AddExplicit(graph, "g_u2", "Assets/U2.prefab", VFSBuildAssetCategory.Asset, 5000, "UI/U2");
            u1.DirectDependencies.Add(uiMat.Guid);
            u2.DirectDependencies.Add(uiMat.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            PlannedPackage bossMatPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == bossMat.Guid));
            PlannedPackage uiMatPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == uiMat.Guid));
            Assert.AreNotEqual(bossMatPkg.PackageName, uiMatPkg.PackageName);
            Assert.IsFalse(uiMatPkg.DirectDependencies.Contains(bossMatPkg.PackageName));
        }

        [Test]
        public void PackageLevelCycle_PrefersIsolatingLargestCulpritAsset()
        {
            // DirA: bigCulprit (500KB) -> DirB.b2; DirA.a2 (100KB)
            // DirB: smallCulprit (80KB) -> DirA.a2; DirB.b2 (200KB)
            // 两条局部破环路径中，应优先拆出体积更大的肇事资产 bigCulprit (500KB)
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var bigCulprit = AddNode(graph, "g_a1", "Assets/ModA/a1.mat", VFSBuildAssetCategory.Asset, 500UL * 1024UL);
            var a2 = AddNode(graph, "g_a2", "Assets/ModA/a2.png", VFSBuildAssetCategory.Asset, 100UL * 1024UL);
            var smallCulprit = AddNode(graph, "g_b1", "Assets/ModB/b1.mat", VFSBuildAssetCategory.Asset, 80UL * 1024UL);
            var b2 = AddNode(graph, "g_b2", "Assets/ModB/b2.png", VFSBuildAssetCategory.Asset, 200UL * 1024UL);
            bigCulprit.DirectDependencies.Add(b2.Guid);
            smallCulprit.DirectDependencies.Add(a2.Guid);

            var r1 = AddExplicit(graph, "g_r1", "Assets/R1.prefab", VFSBuildAssetCategory.Asset, 5000, "G/R1");
            var r2 = AddExplicit(graph, "g_r2", "Assets/R2.prefab", VFSBuildAssetCategory.Asset, 5000, "G/R2");
            foreach (string guid in new[] { bigCulprit.Guid, a2.Guid, smallCulprit.Guid, b2.Guid })
            {
                r1.DirectDependencies.Add(guid);
                r2.DirectDependencies.Add(guid);
            }

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.AreEqual(1, plan.BrokenCycleCount);
            Assert.IsFalse(HasAnyCycle(plan.Packages));
            Assert.IsTrue(plan.Packages.Any(p => p.PackageName == "shared_acyclic_g_a1"));
        }

        [Test]
        public void SharedThresholds_ExactBoundaries_2MBAnd512KB()
        {
            const ulong TwoMb = 2UL * 1024UL * 1024UL;
            const ulong HalfMb = 512UL * 1024UL;

            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            // 1. 2MB 精确边界：2MB-1 留在 SharedDir，2MB 独立成 SharedLarge
            var belowLarge = AddNode(graph, "g_below_2m", "Assets/Shared/LargeCheck/Below2M.png", VFSBuildAssetCategory.Asset, TwoMb - 1);
            var exactLarge = AddNode(graph, "g_exact_2m", "Assets/Shared/LargeCheck/Exact2M.png", VFSBuildAssetCategory.Asset, TwoMb);

            // 2. 512KB 精确边界（按纯叶子物理目录包总大小判定）：512KB-1 目录进 8 桶，512KB 目录留在 SharedDir
            var belowTiny = AddNode(graph, "g_below_512k", "Assets/Shared/LeafBelow/Below512K.png", VFSBuildAssetCategory.Asset, HalfMb - 1);
            var exactTiny = AddNode(graph, "g_exact_512k", "Assets/Shared/LeafExact/Exact512K.png", VFSBuildAssetCategory.Asset, HalfMb);

            var r1 = AddExplicit(graph, "g_r1", "Assets/R1.prefab", VFSBuildAssetCategory.Asset, 4096, "G/R1");
            var r2 = AddExplicit(graph, "g_r2", "Assets/R2.prefab", VFSBuildAssetCategory.Asset, 4096, "G/R2");
            foreach (string guid in new[] { belowLarge.Guid, exactLarge.Guid, belowTiny.Guid, exactTiny.Guid })
            {
                r1.DirectDependencies.Add(guid);
                r2.DirectDependencies.Add(guid);
            }

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            PlannedPackage belowLargePkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == belowLarge.Guid));
            PlannedPackage exactLargePkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == exactLarge.Guid));
            PlannedPackage belowTinyPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == belowTiny.Guid));
            PlannedPackage exactTinyPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == exactTiny.Guid));

            Assert.IsTrue(belowLargePkg.GroupingTag.StartsWith("SharedDir:", StringComparison.Ordinal), "2MB-1 不应被误判为 SharedLarge。");
            Assert.AreEqual("SharedLarge", exactLargePkg.GroupingTag, "精确 2MB 必须独立为 SharedLarge。");
            Assert.AreEqual("SharedTinyLeafBucket", belowTinyPkg.GroupingTag, "512KB-1 纯叶子必须进入极小叶子哈希桶。");
            Assert.IsTrue(exactTinyPkg.GroupingTag.StartsWith("SharedDir:", StringComparison.Ordinal), "精确 512KB 纯叶子应保留在 SharedDir。");
        }

        [Test]
        public void BuildPlan_IsDeterministicAcrossInputOrderAndRepeatedRuns()
        {
            Dictionary<string, VFSBuildAssetNode> CreateGraph(bool reverseInsert)
            {
                var nodes = new List<VFSBuildAssetNode>();
                VFSBuildAssetNode Make(string guid, string path, VFSBuildAssetCategory cat, ulong size)
                {
                    var n = new VFSBuildAssetNode(guid, path, cat, size);
                    nodes.Add(n);
                    return n;
                }

                var shader = Make("g_shd", "Assets/Shaders/S.shader", VFSBuildAssetCategory.CustomShader, 2048);
                var big = Make("g_big", "Assets/Shared/Big.png", VFSBuildAssetCategory.Asset, 3UL * 1024UL * 1024UL);
                var leaf1 = Make("g_l1", "Assets/Leaves/L1.png", VFSBuildAssetCategory.Asset, 8192);
                var leaf2 = Make("g_l2", "Assets/Leaves/L2.png", VFSBuildAssetCategory.Asset, 16384);
                var cycA = Make("g_ca", "Assets/Cyc/A.prefab", VFSBuildAssetCategory.Asset, 4096);
                var cycB = Make("g_cb", "Assets/Cyc/B.prefab", VFSBuildAssetCategory.Asset, 4096);
                cycA.AddExplicitPlacement("Disk/CycA");
                cycB.AddExplicitPlacement("Disk/CycB");
                cycA.DirectDependencies.Add(cycB.Guid);
                cycB.DirectDependencies.Add(cycA.Guid);

                var m1 = Make("g_m1", "Assets/Icons/I1.png", VFSBuildAssetCategory.Asset, 1024);
                var m2 = Make("g_m2", "Assets/Icons/I2.png", VFSBuildAssetCategory.Asset, 1024);
                m1.AddExplicitPlacement("Disk/Icons/I1", "Disk/Icons");
                m2.AddExplicitPlacement("Disk/Icons/I2", "Disk/Icons");

                var p1 = Make("g_p1", "Assets/P1.prefab", VFSBuildAssetCategory.Asset, 10000);
                var p2 = Make("g_p2", "Assets/P2.prefab", VFSBuildAssetCategory.Asset, 10000);
                p1.AddExplicitPlacement("Disk/P1");
                p2.AddExplicitPlacement("Disk/P2");
                foreach (string dep in new[] { shader.Guid, big.Guid, leaf1.Guid, leaf2.Guid })
                {
                    p1.DirectDependencies.Add(dep);
                    p2.DirectDependencies.Add(dep);
                }

                if (reverseInsert)
                    nodes.Reverse();

                var dict = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < nodes.Count; i++)
                    dict.Add(nodes[i].Guid, nodes[i]);
                return dict;
            }

            static string Snapshot(VFSGroupingResult r)
            {
                IEnumerable<string> pkgLines = r.Packages
                    .OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase)
                    .Select(p =>
                    {
                        string assets = string.Join(",", p.Assets.Select(a => a.Guid).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                        string deps = string.Join(",", p.DirectDependencies.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                        return $"{p.PackageName}|{p.PackageType}|{p.IsResident}|A=[{assets}]|D=[{deps}]";
                    });
                IEnumerable<string> expLines = r.ExplicitAssets
                    .OrderBy(a => a.VfsPath, StringComparer.OrdinalIgnoreCase)
                    .Select(a => $"{a.VfsPath}->{a.Guid}->{a.PackageName}");
                return string.Join("\n", pkgLines.Concat(expLines));
            }

            VFSGroupingResult forward1 = VFSBundleGrouper.BuildPlan(CreateGraph(false), new VFSGroupingOptions());
            VFSGroupingResult forward2 = VFSBundleGrouper.BuildPlan(CreateGraph(false), new VFSGroupingOptions());
            VFSGroupingResult reversed = VFSBundleGrouper.BuildPlan(CreateGraph(true), new VFSGroupingOptions());

            Assert.AreEqual(Snapshot(forward1), Snapshot(forward2), "相同输入重复试算结果必须完全一致。");
            Assert.AreEqual(Snapshot(forward1), Snapshot(reversed), "不同字典插入顺序的试算结果必须完全一致。");
        }

        [Test]
        public void DualAssetAndRaw_CoexistsWithMergeBundleAndSeparateRawPackage()
        {
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            // 同一物理 PNG 位于开启 MergeBundle 的目录下，设置为 Asset + Raw：
            // 普通资产保留在目录合并包内，同时额外导出独立 RawFile 包，两者共享同一 VfsPath 与真实 GUID
            AddExplicit(graph, "g_png", "Assets/UI/Avatar.png", VFSBuildAssetCategory.Asset, 4096, "UI/Icons/Avatar", "UI/Icons");
            AddExplicit(graph, "g_png", "Assets/UI/Avatar.png", VFSBuildAssetCategory.RawFile, 4096, "UI/Icons/Avatar", mergedFolder: null);
            AddExplicit(graph, "g_other", "Assets/UI/Other.png", VFSBuildAssetCategory.Asset, 4096, "UI/Icons/Other", "UI/Icons");

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            PlannedPackage folderPkg = plan.Packages.FirstOrDefault(p => p.GroupingTag == "FolderMerge:UI/Icons");
            PlannedPackage rawPkg = plan.Packages.FirstOrDefault(p => p.PackageName == "raw_g_png");

            Assert.IsNotNull(folderPkg, "Asset + Raw 不应把普通资产从 MergeBundle 中排除。");
            Assert.IsNotNull(rawPkg, "Asset + Raw 必须额外生成独立 RawFile 包。");
            Assert.AreEqual(VFSPackageType.RawFile, rawPkg.PackageType);
            Assert.AreEqual(2, folderPkg.Assets.Count);
            Assert.IsTrue(folderPkg.Assets.Any(a => a.Guid == "g_png"));

            List<VFSAssetInfo> avatarEntries = plan.ExplicitAssets
                .Where(e => string.Equals(e.VfsPath, "UI/Icons/Avatar", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.AreEqual(2, avatarEntries.Count);
            Assert.IsTrue(avatarEntries.Any(e => e.Kind == VFSAssetKind.Asset && e.PackageName == folderPkg.PackageName && e.Guid == "g_png"));
            Assert.IsTrue(avatarEntries.Any(e => e.Kind == VFSAssetKind.RawFile && e.PackageName == rawPkg.PackageName && e.Guid == "g_png"));
        }

        [Test]
        public void BreakDependencyCycles_PreservesMergedTrueAssetScc_InsideMergeBundleFolder()
        {
            // P0-2 回归：合包目录 P = { A, B, C }，独立包 Q = { X }，边 A <-> B，A -> X -> C。
            // Tarjan SCC 识别出 {A, B} 后，后续包级破环必须将 {A, B} 作为不可拆分的原子单元整体移出，不能撕裂成跨包残环。
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var a = AddExplicit(graph, "g_a", "Assets/P/A.prefab", VFSBuildAssetCategory.Asset, 10000, "Disk/P/A", mergedFolder: "Disk/P");
            var b = AddExplicit(graph, "g_b", "Assets/P/B.prefab", VFSBuildAssetCategory.Asset, 10000, "Disk/P/B", mergedFolder: "Disk/P");
            var c = AddExplicit(graph, "g_c", "Assets/P/C.prefab", VFSBuildAssetCategory.Asset, 10000, "Disk/P/C", mergedFolder: "Disk/P");
            var x = AddExplicit(graph, "g_x", "Assets/Q/X.prefab", VFSBuildAssetCategory.Asset, 10000, "Disk/Q/X");

            a.DirectDependencies.Add(b.Guid);
            b.DirectDependencies.Add(a.Guid);
            a.DirectDependencies.Add(x.Guid);
            x.DirectDependencies.Add(c.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.IsFalse(HasAnyCycle(plan.Packages), "破环后输出分包图必须严格无环。");
            PlannedPackage pkgA = plan.Packages.First(p => p.Assets.Any(n => n.Guid == a.Guid));
            PlannedPackage pkgB = plan.Packages.First(p => p.Assets.Any(n => n.Guid == b.Guid));
            PlannedPackage pkgC = plan.Packages.First(p => p.Assets.Any(n => n.Guid == c.Guid));
            Assert.AreSame(pkgA, pkgB, "真实资产互引 SCC {A, B} 严禁被包级破环撕裂到不同包中。");
            Assert.AreNotSame(pkgA, pkgC, "应将 {A, B} 与 C 分离以打破 P <-> Q 环路。");
        }

        [Test]
        public void BreakDependencyCycles_NeverSplitsCycleMergedScc_EvenWhenSccAssetIsLargerThanSharedDirCulprit()
        {
            // P0-2 回归（无 MergeBundle 场景）：
            // cycle_merged = { A(500KB) <-> B(10KB) }，共享目录 DirY = { Y(100KB), Z(80KB) }，边 A -> Y，Z -> B。
            // 虽然 A(500KB) > Z(80KB)，但 cycle_merged 仅包含 1 个不可拆 SCC 单元，必须转而拆出 DirY 中的 Z。
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var a = AddExplicit(graph, "g_ca", "Assets/Cyc/A.prefab", VFSBuildAssetCategory.Asset, 500UL * 1024UL, "Disk/CycA");
            var b = AddExplicit(graph, "g_cb", "Assets/Cyc/B.prefab", VFSBuildAssetCategory.Asset, 10UL * 1024UL, "Disk/CycB");
            var y = AddNode(graph, "g_y", "Assets/DirY/Y.mat", VFSBuildAssetCategory.Asset, 100UL * 1024UL);
            var z = AddNode(graph, "g_z", "Assets/DirY/Z.mat", VFSBuildAssetCategory.Asset, 80UL * 1024UL);
            var r1 = AddExplicit(graph, "g_r1", "Assets/R1.prefab", VFSBuildAssetCategory.Asset, 4096, "Disk/R1");
            var r2 = AddExplicit(graph, "g_r2", "Assets/R2.prefab", VFSBuildAssetCategory.Asset, 4096, "Disk/R2");

            a.DirectDependencies.Add(b.Guid);
            b.DirectDependencies.Add(a.Guid);
            a.DirectDependencies.Add(y.Guid);
            z.DirectDependencies.Add(b.Guid);
            r1.DirectDependencies.Add(y.Guid);
            r1.DirectDependencies.Add(z.Guid);
            r2.DirectDependencies.Add(y.Guid);
            r2.DirectDependencies.Add(z.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.IsFalse(HasAnyCycle(plan.Packages), "输出分包图必须严格无环。");
            PlannedPackage pkgA = plan.Packages.First(p => p.Assets.Any(n => n.Guid == a.Guid));
            PlannedPackage pkgB = plan.Packages.First(p => p.Assets.Any(n => n.Guid == b.Guid));
            Assert.AreSame(pkgA, pkgB, "单 SCC 单元的 cycle_merged 包严禁被拆裂。");
            Assert.IsTrue(plan.Packages.Any(p => p.PackageName == "shared_acyclic_g_z"), "应拆出 DirY 中引发回边的 Z。");
        }

        [Test]
        public void BreakDependencyCycles_ThrowsOnUnbreakableResidualCycleWithResidentPackage()
        {
            // P0-2 终态 DAG 门禁：若常驻包与单资产包存在不可破环（如 CustomShader <-> 单资产），必须抛异常阻断构建而非静默留环。
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
            var shader = AddNode(graph, "g_shd", "Assets/Shaders/S.shader", VFSBuildAssetCategory.CustomShader, 2048);
            var asset = AddExplicit(graph, "g_x", "Assets/X.mat", VFSBuildAssetCategory.Asset, 4096, "Disk/X");
            shader.DirectDependencies.Add(asset.Guid);
            asset.DirectDependencies.Add(shader.Guid);

            Assert.Throws<InvalidOperationException>(() => VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions()));
        }

        [Test]
        public void CustomShaders_AndPackageAssetsRawOrder_AreDeterministicAcrossInputOrder()
        {
            // P2-9 回归：不同字典插入顺序下，vfs_custom_shaders 与合并包的 Assets 原始顺序必须严格一致（不能依赖未排序枚举）。
            VFSGroupingResult Run(bool reversed)
            {
                var nodes = new List<VFSBuildAssetNode>
                {
                    new VFSBuildAssetNode("g_shd_c", "Assets/Shaders/C.shader", VFSBuildAssetCategory.CustomShader, 1024),
                    new VFSBuildAssetNode("g_shd_a", "Assets/Shaders/A.shader", VFSBuildAssetCategory.CustomShader, 1024),
                    new VFSBuildAssetNode("g_shd_b", "Assets/Shaders/B.shader", VFSBuildAssetCategory.CustomShader, 1024),
                };
                var i2 = new VFSBuildAssetNode("g_i2", "Assets/UI/B.png", VFSBuildAssetCategory.Asset, 1024);
                i2.AddExplicitPlacement("UI/Icons/B", "UI/Icons");
                var i1 = new VFSBuildAssetNode("g_i1", "Assets/UI/A.png", VFSBuildAssetCategory.Asset, 1024);
                i1.AddExplicitPlacement("UI/Icons/A", "UI/Icons");
                nodes.Add(i2);
                nodes.Add(i1);

                if (reversed)
                    nodes.Reverse();

                var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < nodes.Count; i++)
                    graph.Add(nodes[i].GraphKey, nodes[i]);

                return VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());
            }

            VFSGroupingResult forward = Run(false);
            VFSGroupingResult reverse = Run(true);

            string[] shadersForward = forward.Packages.First(p => p.PackageName == VFSManifest.CustomShadersPackageName).Assets.Select(a => a.Guid).ToArray();
            string[] shadersReverse = reverse.Packages.First(p => p.PackageName == VFSManifest.CustomShadersPackageName).Assets.Select(a => a.Guid).ToArray();
            CollectionAssert.AreEqual(shadersForward, shadersReverse, "vfs_custom_shaders 内部资产顺序必须与输入字典顺序无关。");

            string[] folderForward = forward.Packages.First(p => p.GroupingTag == "FolderMerge:UI/Icons").Assets.Select(a => a.Guid).ToArray();
            string[] folderReverse = reverse.Packages.First(p => p.GroupingTag == "FolderMerge:UI/Icons").Assets.Select(a => a.Guid).ToArray();
            CollectionAssert.AreEqual(folderForward, folderReverse, "合并包内部资产顺序必须与输入字典顺序无关。");
        }

        [Test]
        public void LargeSceneExclusiveLeaves_BelowSplitThreshold_StaysFullyInlined()
        {
            const ulong Mb = 1024UL * 1024UL;
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            var scene = AddExplicit(graph, "g_scene_small", "Assets/Scenes/Small.unity", VFSBuildAssetCategory.Scene, 4 * Mb, "Scenes/Small");
            var t1 = AddNode(graph, "g_t1", "Assets/Art/Tex/T1.png", VFSBuildAssetCategory.Asset, 32 * Mb);
            var t2 = AddNode(graph, "g_t2", "Assets/Art/Tex/T2.png", VFSBuildAssetCategory.Asset, 32 * Mb - 1);
            scene.DirectDependencies.Add(t1.Guid);
            scene.DirectDependencies.Add(t2.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            Assert.AreEqual(0, plan.SceneExclusiveSplitPackageCount, "独占内联总重 64MB-1 未达 64MB 阈值时不应触发二次拆分。");
            Assert.AreEqual(0, plan.SceneExclusiveSplitAssetCount);
            Assert.AreEqual(1, plan.Packages.Count);
            Assert.AreEqual(2, plan.Packages[0].InlinedImplicitAssets.Count);
        }

        [Test]
        public void LargeSceneExclusiveLeaves_SchemeAPlus_SplitsLargeSingle_Dir_LargeDirBuckets_AndKeepsTinyAndNonLeavesInlined()
        {
            const ulong Mb = 1024UL * 1024UL;

            VFSGroupingResult BuildScenePlan(bool includeExtraFlatFile)
            {
                var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

                var shader = AddNode(graph, "g_custom_shd", "Assets/Shaders/Env.shader", VFSBuildAssetCategory.CustomShader, 4096);
                var scene = AddExplicit(graph, "g_scene_env", "Assets/Scenes/Level1_Env.unity", VFSBuildAssetCategory.Scene, 4 * Mb, "Scenes/Level1_Env");

                // 1. 超大独占纯叶子（>= 16MB）：独立成包（含依赖常驻 Shader 的纯叶子模型也应视为纯叶子）
                var giantTex1 = AddNode(graph, "g_giant_sky", "Assets/Art/Sky/Skybox.asset", VFSBuildAssetCategory.Asset, 42 * Mb);
                var giantTex2 = AddNode(graph, "g_giant_exact16", "Assets/Art/Sky/Exact16.png", VFSBuildAssetCategory.Asset, 16 * Mb);
                var giantLeafWithResidentDep = AddNode(graph, "g_giant_mesh", "Assets/Art/Hero/Statue.fbx", VFSBuildAssetCategory.Asset, 20 * Mb);
                giantLeafWithResidentDep.DirectDependencies.Add(shader.Guid);

                // 2. 正常物理目录（[2MB, 128MB)）：Shipyard 目录下 2 张中图共 20MB -> 1 个场景目录包
                var ship1 = AddNode(graph, "g_ship_1", "Assets/Art/Shipyard/Hull_D.png", VFSBuildAssetCategory.Asset, 10 * Mb);
                var ship2 = AddNode(graph, "g_ship_2", "Assets/Art/Shipyard/Hull_N.png", VFSBuildAssetCategory.Asset, 10 * Mb);

                // 3. 超重扁平目录（>= 128MB）：FlatMega 下 16 张 10MB 图共 160MB -> 按 GUID 固定拆入最多 8 个子桶
                var flatNodes = new List<VFSBuildAssetNode>();
                int flatCount = includeExtraFlatFile ? 17 : 16;
                for (int i = 0; i < flatCount; i++)
                {
                    VFSBuildAssetNode f = AddNode(graph, $"g_flat_{i:D2}", $"Assets/Art/FlatMega/Tex_{i:D2}.png", VFSBuildAssetCategory.Asset, 10 * Mb);
                    flatNodes.Add(f);
                    scene.DirectDependencies.Add(f.Guid);
                }

                // 4. 极碎目录（< 2MB）：TinyProps 下 2 张小图共 2MB-1 -> 保留场景内联
                var tiny1 = AddNode(graph, "g_tiny_1", "Assets/Art/TinyProps/Decal1.png", VFSBuildAssetCategory.Asset, 1 * Mb);
                var tiny2 = AddNode(graph, "g_tiny_2", "Assets/Art/TinyProps/Decal2.png", VFSBuildAssetCategory.Asset, 1 * Mb - 1);

                // 5. 非叶子独占资产（即使自身超过 16MB，因依赖未分配独占材质/贴图，绝不能拆出以防双份冗余）
                var exclMat = AddNode(graph, "g_excl_mat", "Assets/Art/Mats/Ship.mat", VFSBuildAssetCategory.Asset, 4096);
                exclMat.DirectDependencies.Add(ship1.Guid);
                exclMat.DirectDependencies.Add(shader.Guid);
                var exclPrefab = AddNode(graph, "g_excl_prefab", "Assets/Art/Prefabs/ShipRoot.prefab", VFSBuildAssetCategory.Asset, 18 * Mb);
                exclPrefab.DirectDependencies.Add(exclMat.Guid);

                foreach (string dep in new[]
                {
                    giantTex1.Guid, giantTex2.Guid, giantLeafWithResidentDep.Guid,
                    ship1.Guid, ship2.Guid, tiny1.Guid, tiny2.Guid, exclPrefab.Guid
                })
                {
                    scene.DirectDependencies.Add(dep);
                }

                return VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());
            }

            VFSGroupingResult plan1 = BuildScenePlan(includeExtraFlatFile: false);
            VFSGroupingResult plan2 = BuildScenePlan(includeExtraFlatFile: true);

            Assert.IsFalse(HasAnyCycle(plan1.Packages), "场景二次拆分后必须构成严格无环 DAG。");
            Assert.IsFalse(HasAnyCycle(plan2.Packages));

            // 校验超大单文件独立成包
            PlannedPackage giantSkyPkg = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == "g_giant_sky"));
            PlannedPackage giantExactPkg = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == "g_giant_exact16"));
            PlannedPackage giantMeshPkg = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == "g_giant_mesh"));
            Assert.AreEqual("scene_excl_large_g_giant_sky", giantSkyPkg.PackageName);
            Assert.AreEqual("SceneExclLarge:Level1_Env", giantSkyPkg.GroupingTag);
            Assert.AreEqual("scene_excl_large_g_giant_exact16", giantExactPkg.PackageName);
            Assert.AreEqual("scene_excl_large_g_giant_mesh", giantMeshPkg.PackageName);
            Assert.IsTrue(giantMeshPkg.DirectDependencies.Contains(VFSManifest.CustomShadersPackageName));

            // 校验中等物理目录聚为 1 包
            PlannedPackage shipPkg1 = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == "g_ship_1"));
            PlannedPackage shipPkg2 = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == "g_ship_2"));
            Assert.AreSame(shipPkg1, shipPkg2);
            Assert.AreEqual("SceneExclDir:Assets/Art/Shipyard", shipPkg1.GroupingTag);

            // 校验超重扁平目录拆为 <= 8 个确定性子桶，且新增文件后既有文件零跳桶
            List<PlannedPackage> flatBuckets1 = plan1.Packages
                .Where(p => p.GroupingTag == "SceneExclBucket:Assets/Art/FlatMega")
                .ToList();
            Assert.GreaterOrEqual(flatBuckets1.Count, 2, "160MB 超重目录应拆入多个子桶。");
            Assert.LessOrEqual(flatBuckets1.Count, 8, "超重目录子桶数不得超过默认上限 8。");
            for (int i = 0; i < 16; i++)
            {
                string guid = $"g_flat_{i:D2}";
                string pkgBefore = plan1.Packages.First(p => p.Assets.Any(a => a.Guid == guid)).PackageName;
                string pkgAfter = plan2.Packages.First(p => p.Assets.Any(a => a.Guid == guid)).PackageName;
                Assert.AreEqual(pkgBefore, pkgAfter, $"超重目录新增文件后，既有资产 {guid} 不得跳桶。");
            }

            // 校验碎目录与非叶子资产继续内联在场景包内，场景主包大幅瘦身
            PlannedPackage scenePkg = plan1.Packages.First(p => p.PackageType == VFSPackageType.SceneBundle);
            Assert.IsTrue(scenePkg.InlinedImplicitAssets.Any(a => a.Guid == "g_tiny_1"));
            Assert.IsTrue(scenePkg.InlinedImplicitAssets.Any(a => a.Guid == "g_tiny_2"));
            Assert.IsTrue(scenePkg.InlinedImplicitAssets.Any(a => a.Guid == "g_excl_mat"));
            Assert.IsTrue(scenePkg.InlinedImplicitAssets.Any(a => a.Guid == "g_excl_prefab"));
            Assert.IsTrue(scenePkg.DirectDependencies.Contains(giantSkyPkg.PackageName));
            Assert.IsTrue(scenePkg.DirectDependencies.Contains(shipPkg1.PackageName));
            Assert.Greater(plan1.SceneExclusiveSplitPackageCount, 4);
            Assert.AreEqual(3 + 2 + 16, plan1.SceneExclusiveSplitAssetCount);
        }

        [Test]
        public void LargeSceneExclusiveLeaves_TwoScenesWithSamePhysicalDirAndSimilarGuidPrefix_NeverCollide()
        {
            const ulong Mb = 1024UL * 1024UL;
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            // 两个场景故意共用相同前 8 位 GUID 前缀 "g_scene_"，且各自独占同一物理目录 Assets/Art/SharedFolder 下的不同贴图
            var s1 = AddExplicit(graph, "g_scene_001", "Assets/Scenes/S1.unity", VFSBuildAssetCategory.Scene, 2 * Mb, "Scenes/S1");
            var s2 = AddExplicit(graph, "g_scene_002", "Assets/Scenes/S2.unity", VFSBuildAssetCategory.Scene, 2 * Mb, "Scenes/S2");

            var s1Big = AddNode(graph, "g_s1_big", "Assets/Art/Big/S1Big.png", VFSBuildAssetCategory.Asset, 70 * Mb);
            var s2Big = AddNode(graph, "g_s2_big", "Assets/Art/Big/S2Big.png", VFSBuildAssetCategory.Asset, 70 * Mb);
            var s1Mid = AddNode(graph, "g_s1_mid", "Assets/Art/SharedFolder/S1Mid.png", VFSBuildAssetCategory.Asset, 5 * Mb);
            var s2Mid = AddNode(graph, "g_s2_mid", "Assets/Art/SharedFolder/S2Mid.png", VFSBuildAssetCategory.Asset, 5 * Mb);
            var commonTex = AddNode(graph, "g_common_tex", "Assets/Art/SharedFolder/Common.png", VFSBuildAssetCategory.Asset, 5 * Mb);

            s1.DirectDependencies.Add(s1Big.Guid);
            s1.DirectDependencies.Add(s1Mid.Guid);
            s1.DirectDependencies.Add(commonTex.Guid);

            s2.DirectDependencies.Add(s2Big.Guid);
            s2.DirectDependencies.Add(s2Mid.Guid);
            s2.DirectDependencies.Add(commonTex.Guid);

            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, new VFSGroupingOptions());

            PlannedPackage s1MidPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == s1Mid.Guid));
            PlannedPackage s2MidPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == s2Mid.Guid));
            PlannedPackage commonPkg = plan.Packages.First(p => p.Assets.Any(a => a.Guid == commonTex.Guid));

            Assert.AreNotEqual(s1MidPkg.PackageName, s2MidPkg.PackageName, "两场景各自独占的同目录资产必须按场景哈希隔离，绝不能合入同包。");
            Assert.AreEqual("SharedLarge", commonPkg.GroupingTag, "被两个场景共同引用的 5MB 资产应走共享大包规则而非场景独占拆包。");

            PlannedPackage s1Pkg = plan.Packages.First(p => p.PackageName == "scene_g_scene_001");
            PlannedPackage s2Pkg = plan.Packages.First(p => p.PackageName == "scene_g_scene_002");
            Assert.IsTrue(s1Pkg.DirectDependencies.Contains(s1MidPkg.PackageName));
            Assert.IsFalse(s1Pkg.DirectDependencies.Contains(s2MidPkg.PackageName));
            Assert.IsTrue(s2Pkg.DirectDependencies.Contains(s2MidPkg.PackageName));
            Assert.IsFalse(s2Pkg.DirectDependencies.Contains(s1MidPkg.PackageName));
        }

        [Test]
        public void LargeSceneExclusiveLeaves_CanBeDisabledByZeroThreshold()
        {
            const ulong Mb = 1024UL * 1024UL;
            var graph = new Dictionary<string, VFSBuildAssetNode>(StringComparer.OrdinalIgnoreCase);

            var scene = AddExplicit(graph, "g_scene_huge", "Assets/Scenes/Huge.unity", VFSBuildAssetCategory.Scene, 4 * Mb, "Scenes/Huge");
            var bigTex = AddNode(graph, "g_huge_tex", "Assets/Art/Huge.png", VFSBuildAssetCategory.Asset, 200 * Mb);
            scene.DirectDependencies.Add(bigTex.Guid);

            var options = new VFSGroupingOptions { SceneExclusiveSplitThresholdBytes = 0 };
            VFSGroupingResult plan = VFSBundleGrouper.BuildPlan(graph, options);

            Assert.AreEqual(0, plan.SceneExclusiveSplitPackageCount);
            Assert.AreEqual(1, plan.Packages.Count);
            Assert.AreEqual(1, plan.Packages[0].InlinedImplicitAssets.Count);
        }

        private static VFSBuildAssetNode AddNode(
            Dictionary<string, VFSBuildAssetNode> graph,
            string guid,
            string unityPath,
            VFSBuildAssetCategory category,
            ulong size)
        {
            var node = new VFSBuildAssetNode(guid, unityPath, category, size);
            graph.Add(node.GraphKey, node);
            return node;
        }

        private static VFSBuildAssetNode AddExplicit(
            Dictionary<string, VFSBuildAssetNode> graph,
            string guid,
            string unityPath,
            VFSBuildAssetCategory category,
            ulong size,
            string vfsPath,
            string mergedFolder = null)
        {
            VFSBuildAssetNode node = AddNode(graph, guid, unityPath, category, size);
            node.AddExplicitPlacement(vfsPath, mergedFolder);
            return node;
        }

        private static bool HasAnyCycle(List<PlannedPackage> packages)
        {
            var map = packages.ToDictionary(p => p.PackageName, StringComparer.OrdinalIgnoreCase);
            var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            bool Dfs(string name)
            {
                state[name] = 1;
                foreach (string dep in map[name].DirectDependencies)
                {
                    if (!map.ContainsKey(dep)) continue;
                    state.TryGetValue(dep, out int s);
                    if (s == 1) return true;
                    if (s == 0 && Dfs(dep)) return true;
                }
                state[name] = 2;
                return false;
            }

            foreach (string name in map.Keys)
            {
                state.TryGetValue(name, out int s);
                if (s == 0 && Dfs(name))
                    return true;
            }
            return false;
        }
    }
}
