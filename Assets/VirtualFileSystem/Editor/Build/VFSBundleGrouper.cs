using System;
using System.Collections.Generic;
using System.Linq;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS 核心自动分包器（最终定稿版）：
    /// 1. RawFile：1 文件 = 1 RawFile（不进 AB）。
    /// 2. Scene：1 场景 = 1 SceneBundle（严格隔离）。
    /// 3. CustomShader：统一收拢至常驻公共包 vfs_custom_shaders。
    /// 4. 显式普通资产：默认 1 资产 = 1 包（GUID 命名，多路径同 GUID 零冗余）；开启“合并打包”的目录合为 1 包。
    /// 5. 资产级真环（如组件互引 PrefabA &lt;-&gt; PrefabB）：Tarjan SCC 自动合并至同一包。
    /// 6. 隐式依赖：独占内联；共享依赖（≥2 个包引用）保持严格零冗余：
    ///    - ≥ 2MB：按 GUID 自动独立成包；
    ///    - 其余按自身 Unity 物理目录聚合（不跨目录猜测父级，杜绝跨模块大依赖污染）；
    ///    - &lt; 512KB 且无对外普通依赖的“纯叶子小共享资产”，按自身 GUID 的 FNV-1a 确定性哈希分入 8 个固定桶；
    /// 7. 超大场景独占纯叶子二次拆分（方案 A+，仅当场景独占内联 ≥ 64MB 时触发，数学上 0 冗余、0 造环）：
    ///    - 纯叶子单文件 ≥ 16MB：按 GUID 独立成包；
    ///    - 其余纯叶子限定在当前场景作用域内按物理目录聚包：&lt; 2MB 碎目录继续内联，≥ 128MB 超重目录按 GUID 确定性哈希拆入固定 8 桶；
    /// 8. 包级假环：强制 DAG 环检测，优先拆出引发回边的最大肇事资产，保证 100% 无环。
    /// </summary>
    public static class VFSBundleGrouper
    {
        public static VFSGroupingResult BuildPlan(
            IReadOnlyDictionary<string, VFSBuildAssetNode> assetGraph,
            VFSGroupingOptions options)
        {
            if (assetGraph == null)
                throw new ArgumentNullException(nameof(assetGraph));

            options = options ?? new VFSGroupingOptions();
            var result = new VFSGroupingResult();

            var packageByName = new Dictionary<string, PlannedPackage>(StringComparer.OrdinalIgnoreCase);
            var assetToPackage = new Dictionary<string, PlannedPackage>(StringComparer.OrdinalIgnoreCase);

            PlannedPackage GetOrCreatePackage(string name, VFSPackageType type, string tag, bool resident = false)
            {
                if (!packageByName.TryGetValue(name, out PlannedPackage pkg))
                {
                    pkg = new PlannedPackage(name, type, tag) { IsResident = resident };
                    packageByName.Add(name, pkg);
                }
                return pkg;
            }

            void AssignAsset(VFSBuildAssetNode node, PlannedPackage pkg)
            {
                if (assetToPackage.TryGetValue(node.GraphKey, out PlannedPackage prev))
                {
                    if (ReferenceEquals(prev, pkg))
                        return;
                    prev.Assets.Remove(node);
                }
                pkg.Assets.Add(node);
                assetToPackage[node.GraphKey] = pkg;
            }

            // 1. 收集所有项目自定义 Shader -> 按 GUID 确定性排序后统一收拢进常驻 vfs_custom_shaders
            var customShaderNodes = new List<VFSBuildAssetNode>();
            foreach (VFSBuildAssetNode node in assetGraph.Values)
            {
                if (node.Category == VFSBuildAssetCategory.CustomShader)
                    customShaderNodes.Add(node);
            }
            customShaderNodes.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));
            for (int i = 0; i < customShaderNodes.Count; i++)
            {
                PlannedPackage shaderPkg = GetOrCreatePackage(
                    VFSManifest.CustomShadersPackageName,
                    VFSPackageType.AssetBundle,
                    "CustomShaders",
                    resident: true);
                AssignAsset(customShaderNodes[i], shaderPkg);
            }

            // 2. 分配所有显式节点（RawFile / Scene / 显式普通资产）
            var explicitNodes = new List<VFSBuildAssetNode>();
            foreach (VFSBuildAssetNode node in assetGraph.Values)
            {
                if (node.IsExplicit)
                    explicitNodes.Add(node);
            }
            explicitNodes.Sort((a, b) => string.Compare(a.GraphKey, b.GraphKey, StringComparison.OrdinalIgnoreCase));

            for (int i = 0; i < explicitNodes.Count; i++)
            {
                VFSBuildAssetNode node = explicitNodes[i];
                if (node.Category == VFSBuildAssetCategory.CustomShader)
                    continue;

                if (node.Category == VFSBuildAssetCategory.RawFile)
                {
                    string rawPkgName = $"raw_{node.Guid.ToLowerInvariant()}";
                    PlannedPackage pkg = GetOrCreatePackage(rawPkgName, VFSPackageType.RawFile, "RawFile");
                    AssignAsset(node, pkg);
                    continue;
                }

                if (node.Category == VFSBuildAssetCategory.Scene)
                {
                    string scenePkgName = $"scene_{node.Guid.ToLowerInvariant()}";
                    PlannedPackage pkg = GetOrCreatePackage(scenePkgName, VFSPackageType.SceneBundle, "Scene");
                    AssignAsset(node, pkg);
                    continue;
                }

                // 显式普通资产：若全部显式落点均归属同一“合并打包”目录，归入目录包；否则 1 资产 = 1 包
                string mergedFolder = node.SingleMergedFolderVfsPath;
                if (!string.IsNullOrEmpty(mergedFolder))
                {
                    string dirHash = VFSUtility.ComputeMd5Hex(mergedFolder.ToLowerInvariant()).Substring(0, 12);
                    string folderPkgName = $"folder_{dirHash}";
                    PlannedPackage pkg = GetOrCreatePackage(folderPkgName, VFSPackageType.AssetBundle, $"FolderMerge:{mergedFolder}");
                    AssignAsset(node, pkg);
                }
                else
                {
                    string assetPkgName = $"asset_{node.Guid.ToLowerInvariant()}";
                    PlannedPackage pkg = GetOrCreatePackage(assetPkgName, VFSPackageType.AssetBundle, "ExplicitAsset");
                    AssignAsset(node, pkg);
                }
            }

            // 2b. 检测真实资产级循环引用（如 PrefabA <-> PrefabB 互相引用）：
            // 将强连通分量（SCC）内互相引用的普通资产自动合并到同一个包，并记录不可拆分 SCC 原子映射，防止后续包级破环撕裂真环。
            result.MergedAssetCycleCount = MergeTrueAssetCycles(
                assetGraph,
                packageByName,
                assetToPackage,
                GetOrCreatePackage,
                AssignAsset,
                out Dictionary<string, List<VFSBuildAssetNode>> sccByAssetGuid);

            // 3. 统计所有隐式依赖被哪些“已分配包（显式包 + 常驻 Shader 包 + 合并循环包）”直接/间接引用
            //    遇到归属其他已分配包的节点立即截断，不穿透到其他显式包内部，杜绝假共享拆包。
            var implicitReferrers = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (PlannedPackage rootPkg in packageByName.Values.OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase))
            {
                if (rootPkg.PackageType == VFSPackageType.RawFile)
                    continue;

                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < rootPkg.Assets.Count; i++)
                    visited.Add(rootPkg.Assets[i].Guid);

                for (int i = 0; i < rootPkg.Assets.Count; i++)
                    CollectImplicitReferrersDfs(rootPkg.Assets[i], rootPkg.PackageName, assetGraph, assetToPackage, visited, implicitReferrers);
            }

            // 4. 筛选共享隐式依赖（引用包数 >= 2）
            var sharedNodes = new List<VFSBuildAssetNode>();
            foreach (KeyValuePair<string, HashSet<string>> kvp in implicitReferrers)
            {
                if (kvp.Value.Count < 2)
                    continue;
                if (assetToPackage.ContainsKey(kvp.Key))
                    continue;
                if (assetGraph.TryGetValue(kvp.Key, out VFSBuildAssetNode node))
                    sharedNodes.Add(node);
            }
            sharedNodes.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));

            // 4a. 大共享单文件按 GUID 自动独立；其余先按物理目录归组
            var dirSharedGroups = new Dictionary<string, List<VFSBuildAssetNode>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < sharedNodes.Count; i++)
            {
                VFSBuildAssetNode node = sharedNodes[i];
                if (options.LargeSharedAssetThresholdBytes > 0 && node.FileSizeBytes >= options.LargeSharedAssetThresholdBytes)
                {
                    string bigName = $"shared_large_{node.Guid.ToLowerInvariant()}";
                    PlannedPackage pkg = GetOrCreatePackage(bigName, VFSPackageType.AssetBundle, "SharedLarge");
                    AssignAsset(node, pkg);
                    continue;
                }

                if (!dirSharedGroups.TryGetValue(node.PhysicalDirectory, out List<VFSBuildAssetNode> list))
                {
                    list = new List<VFSBuildAssetNode>();
                    dirSharedGroups.Add(node.PhysicalDirectory, list);
                }
                list.Add(node);
            }

            // 4b. 按自身 Unity 物理目录分配目录共享包（不再向上盲目猜父目录，避免跨模块非叶子污染）
            var dirPackages = new List<(string dirPath, PlannedPackage pkg)>();
            foreach (KeyValuePair<string, List<VFSBuildAssetNode>> kvp in dirSharedGroups.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kvp.Value.Count == 0)
                    continue;

                string dirHash = VFSUtility.ComputeMd5Hex(kvp.Key.ToLowerInvariant()).Substring(0, 12);
                string pkgName = $"shared_dir_{dirHash}";
                PlannedPackage pkg = GetOrCreatePackage(pkgName, VFSPackageType.AssetBundle, $"SharedDir:{kvp.Key}");
                for (int i = 0; i < kvp.Value.Count; i++)
                    AssignAsset(kvp.Value[i], pkg);
                dirPackages.Add((kvp.Key, pkg));
            }

            // 4c. 极小纯叶子 GUID 确定性哈希分桶：
            // < TinyLeafBucketThreshold 且“无对外普通 Bundle 依赖”的纯叶子小共享目录包，
            // 按资产自身 GUID 的 FNV-1a 确定性哈希装入固定桶（移动/重命名零跳桶、零造环、不拖大贴图、包数严格受桶数上限约束）。
            int bucketCount = Math.Max(1, options.TinyLeafBucketCount);
            if (options.TinyLeafBucketThresholdBytes > 0 && bucketCount > 0)
            {
                for (int i = 0; i < dirPackages.Count; i++)
                {
                    PlannedPackage dirPkg = dirPackages[i].pkg;
                    if (dirPkg.Assets.Count == 0 || dirPkg.EstimatedSourceBytes >= options.TinyLeafBucketThresholdBytes)
                        continue;

                    if (!IsPureLeafSharedPackage(dirPkg, assetGraph, assetToPackage))
                        continue;

                    var assetsToMove = new List<VFSBuildAssetNode>(dirPkg.Assets);
                    for (int a = 0; a < assetsToMove.Count; a++)
                    {
                        VFSBuildAssetNode leaf = assetsToMove[a];
                        uint bucketIndex = VFSUtility.ComputeFnv1a32(leaf.Guid.ToLowerInvariant()) % (uint)bucketCount;
                        string bucketName = $"vfs_shared_tiny_{bucketIndex:D2}";
                        PlannedPackage bucketPkg = GetOrCreatePackage(bucketName, VFSPackageType.AssetBundle, "SharedTinyLeafBucket");
                        AssignAsset(leaf, bucketPkg);
                        result.TinyLeafBucketedAssetCount++;
                    }

                    if (dirPkg.Assets.Count == 0)
                        packageByName.Remove(dirPkg.PackageName);
                }
            }

            // 4d. 超大场景独占纯叶子二次拆分（方案 A+）：
            //     仅针对独占内联预估体积 >= 64MB 的 SceneBundle，剥离其纯叶子独占资产（不依赖其他未分配独占资产），
            //     保证 0 冗余、0 造环、卸载生命周期 100% 随所属场景。
            SplitLargeSceneExclusiveLeaves(
                packageByName,
                assetGraph,
                assetToPackage,
                options,
                GetOrCreatePackage,
                AssignAsset,
                result);

            // 5. 构建包级依赖图并执行基于 SCC 原子单元的 DAG 拓扑环检测与自动破环（终态强制校验无环）
            RebuildPackageDependencies(packageByName, assetGraph, assetToPackage);
            result.BrokenCycleCount = BreakDependencyCycles(packageByName, assetGraph, assetToPackage, sccByAssetGuid);
            PopulateInlinedImplicitAssets(packageByName, assetGraph, assetToPackage);

            // 6. 清理空包并对包列表及各包内资产列表按确定性排序输出（消除跨机字典/枚举顺序漂移）
            foreach (PlannedPackage pkg in packageByName.Values.OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase))
            {
                if (pkg.Assets.Count == 0)
                    continue;
                pkg.Assets.Sort((a, b) =>
                {
                    int cmp = string.Compare(a.UnityAssetPath, b.UnityAssetPath, StringComparison.OrdinalIgnoreCase);
                    return cmp != 0 ? cmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
                });
                result.Packages.Add(pkg);
            }

            for (int i = 0; i < explicitNodes.Count; i++)
            {
                VFSBuildAssetNode node = explicitNodes[i];
                if (!assetToPackage.TryGetValue(node.GraphKey, out PlannedPackage ownerPkg))
                    continue;

                VFSAssetKind kind = node.Category == VFSBuildAssetCategory.Scene
                    ? VFSAssetKind.Scene
                    : node.Category == VFSBuildAssetCategory.RawFile
                        ? VFSAssetKind.RawFile
                        : VFSAssetKind.Asset;

                List<string> sortedPaths = node.VfsPaths
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                for (int p = 0; p < sortedPaths.Count; p++)
                {
                    result.ExplicitAssets.Add(new VFSAssetInfo(
                        sortedPaths[p],
                        node.Guid,
                        node.UnityAssetPath,
                        kind,
                        ownerPkg.PackageName));
                }
            }

            return result;
        }

        private static void SplitLargeSceneExclusiveLeaves(
            Dictionary<string, PlannedPackage> packageByName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage,
            VFSGroupingOptions options,
            Func<string, VFSPackageType, string, bool, PlannedPackage> getOrCreatePackage,
            Action<VFSBuildAssetNode, PlannedPackage> assignAsset,
            VFSGroupingResult result)
        {
            if (options.SceneExclusiveSplitThresholdBytes == 0)
                return;

            var scenePackages = new List<PlannedPackage>();
            foreach (PlannedPackage pkg in packageByName.Values)
            {
                if (pkg.PackageType == VFSPackageType.SceneBundle && pkg.Assets.Count > 0)
                    scenePackages.Add(pkg);
            }
            scenePackages.Sort((a, b) => string.Compare(a.PackageName, b.PackageName, StringComparison.OrdinalIgnoreCase));

            var createdPackageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int s = 0; s < scenePackages.Count; s++)
            {
                PlannedPackage scenePkg = scenePackages[s];
                List<VFSBuildAssetNode> exclusiveNodes = CollectSceneExclusiveNodes(scenePkg, graph, assetToPackage);
                if (exclusiveNodes.Count == 0)
                    continue;

                ulong totalExclusiveBytes = 0UL;
                for (int i = 0; i < exclusiveNodes.Count; i++)
                    totalExclusiveBytes += exclusiveNodes[i].FileSizeBytes;

                if (totalExclusiveBytes < options.SceneExclusiveSplitThresholdBytes)
                    continue;

                // 仅筛选单轮快照下的“纯叶子独占资产”（其直接依赖全部已归属外部包或为空，不依赖场景内其他未分配资产）
                var pureLeaves = new List<VFSBuildAssetNode>();
                for (int i = 0; i < exclusiveNodes.Count; i++)
                {
                    VFSBuildAssetNode candidate = exclusiveNodes[i];
                    if (IsPureExclusiveLeaf(candidate, graph, assetToPackage))
                        pureLeaves.Add(candidate);
                }

                if (pureLeaves.Count == 0)
                    continue;

                pureLeaves.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));

                VFSBuildAssetNode primaryScene = scenePkg.Assets[0];
                string sceneGuidLower = primaryScene.Guid.ToLowerInvariant();
                string sceneHash = VFSUtility.ComputeMd5Hex(sceneGuidLower).Substring(0, 8);
                string sceneDisplayName = System.IO.Path.GetFileNameWithoutExtension(primaryScene.UnityAssetPath);

                // 1. 超大独占纯叶子（>= 16MB）：按 GUID 独立成包
                var dirGroups = new Dictionary<string, List<VFSBuildAssetNode>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < pureLeaves.Count; i++)
                {
                    VFSBuildAssetNode leaf = pureLeaves[i];
                    if (options.SceneExclusiveLargeAssetThresholdBytes > 0 &&
                        leaf.FileSizeBytes >= options.SceneExclusiveLargeAssetThresholdBytes)
                    {
                        string largePkgName = $"scene_excl_large_{leaf.Guid.ToLowerInvariant()}";
                        PlannedPackage largePkg = getOrCreatePackage(
                            largePkgName,
                            VFSPackageType.AssetBundle,
                            $"SceneExclLarge:{sceneDisplayName}",
                            false);
                        assignAsset(leaf, largePkg);
                        createdPackageNames.Add(largePkg.PackageName);
                        result.SceneExclusiveSplitAssetCount++;
                        continue;
                    }

                    if (!dirGroups.TryGetValue(leaf.PhysicalDirectory, out List<VFSBuildAssetNode> list))
                    {
                        list = new List<VFSBuildAssetNode>();
                        dirGroups.Add(leaf.PhysicalDirectory, list);
                    }
                    list.Add(leaf);
                }

                // 2. 其余中小独占纯叶子：限定当前场景内按物理目录聚包（< MinDir 留内联，>= MaxDir 拆固定子桶）
                int subBucketCount = options.SceneExclusiveLargeDirBucketCount;
                foreach (KeyValuePair<string, List<VFSBuildAssetNode>> kvp in dirGroups.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    List<VFSBuildAssetNode> dirAssets = kvp.Value;
                    if (dirAssets.Count == 0)
                        continue;

                    ulong dirBytes = 0UL;
                    for (int i = 0; i < dirAssets.Count; i++)
                        dirBytes += dirAssets[i].FileSizeBytes;

                    if (options.SceneExclusiveMinDirBytes > 0 && dirBytes < options.SceneExclusiveMinDirBytes)
                        continue;

                    string dirHash = VFSUtility.ComputeMd5Hex(kvp.Key.ToLowerInvariant()).Substring(0, 12);
                    bool splitIntoSubBuckets =
                        options.SceneExclusiveMaxDirBytes > 0 &&
                        dirBytes >= options.SceneExclusiveMaxDirBytes &&
                        subBucketCount > 1;

                    if (splitIntoSubBuckets)
                    {
                        for (int i = 0; i < dirAssets.Count; i++)
                        {
                            VFSBuildAssetNode leaf = dirAssets[i];
                            uint bucketIdx = VFSUtility.ComputeFnv1a32(leaf.Guid.ToLowerInvariant()) % (uint)subBucketCount;
                            string bucketPkgName = $"scene_excl_{sceneHash}_dir_{dirHash}_{bucketIdx:D2}";
                            PlannedPackage bucketPkg = getOrCreatePackage(
                                bucketPkgName,
                                VFSPackageType.AssetBundle,
                                $"SceneExclBucket:{kvp.Key}",
                                false);
                            assignAsset(leaf, bucketPkg);
                            createdPackageNames.Add(bucketPkg.PackageName);
                            result.SceneExclusiveSplitAssetCount++;
                        }
                    }
                    else
                    {
                        string dirPkgName = $"scene_excl_{sceneHash}_dir_{dirHash}";
                        PlannedPackage dirPkg = getOrCreatePackage(
                            dirPkgName,
                            VFSPackageType.AssetBundle,
                            $"SceneExclDir:{kvp.Key}",
                            false);
                        for (int i = 0; i < dirAssets.Count; i++)
                        {
                            assignAsset(dirAssets[i], dirPkg);
                            result.SceneExclusiveSplitAssetCount++;
                        }
                        createdPackageNames.Add(dirPkg.PackageName);
                    }
                }
            }

            result.SceneExclusiveSplitPackageCount = createdPackageNames.Count;
        }

        private static List<VFSBuildAssetNode> CollectSceneExclusiveNodes(
            PlannedPackage scenePkg,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            var exclusive = new List<VFSBuildAssetNode>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<VFSBuildAssetNode>();

            for (int i = 0; i < scenePkg.Assets.Count; i++)
            {
                visited.Add(scenePkg.Assets[i].Guid);
                stack.Push(scenePkg.Assets[i]);
            }

            while (stack.Count > 0)
            {
                VFSBuildAssetNode current = stack.Pop();
                foreach (string depGuid in current.DirectDependencies)
                {
                    if (!visited.Add(depGuid))
                        continue;
                    if (assetToPackage.ContainsKey(depGuid))
                        continue;
                    if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                        continue;
                    if (depNode.Category == VFSBuildAssetCategory.CustomShader ||
                        depNode.Category == VFSBuildAssetCategory.RawFile)
                        continue;

                    exclusive.Add(depNode);
                    stack.Push(depNode);
                }
            }

            return exclusive;
        }

        private static bool IsPureExclusiveLeaf(
            VFSBuildAssetNode node,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            foreach (string depGuid in node.DirectDependencies)
            {
                if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                    continue;
                if (depNode.Category == VFSBuildAssetCategory.RawFile)
                    continue;
                if (!assetToPackage.ContainsKey(depGuid))
                    return false;
            }
            return true;
        }

        private static void CollectImplicitReferrersDfs(
            VFSBuildAssetNode current,
            string rootPackageName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assignedPackages,
            HashSet<string> visited,
            Dictionary<string, HashSet<string>> implicitReferrers)
        {
            foreach (string depGuid in current.DirectDependencies)
            {
                if (!visited.Add(depGuid))
                    continue;
                if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                    continue;
                if (depNode.Category == VFSBuildAssetCategory.CustomShader ||
                    depNode.Category == VFSBuildAssetCategory.RawFile)
                    continue;

                // 遇到已归属其他包的资产立即截断，不穿透到对方包内部去误统计其独占依赖
                if (assignedPackages.TryGetValue(depGuid, out PlannedPackage assignedPkg))
                {
                    if (!string.Equals(assignedPkg.PackageName, rootPackageName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else
                {
                    if (!implicitReferrers.TryGetValue(depGuid, out HashSet<string> refs))
                    {
                        refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        implicitReferrers.Add(depGuid, refs);
                    }
                    refs.Add(rootPackageName);
                }

                CollectImplicitReferrersDfs(depNode, rootPackageName, graph, assignedPackages, visited, implicitReferrers);
            }
        }

        /// <summary>
        /// 判定该小共享包是否为“纯叶子包”：其内所有资产的直接/传递依赖除本包和常驻 Shader 包外，不依赖任何其他普通 Bundle。
        /// </summary>
        private static bool IsPureLeafSharedPackage(
            PlannedPackage pkg,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<VFSBuildAssetNode>();
            for (int i = 0; i < pkg.Assets.Count; i++)
            {
                visited.Add(pkg.Assets[i].Guid);
                stack.Push(pkg.Assets[i]);
            }

            while (stack.Count > 0)
            {
                VFSBuildAssetNode current = stack.Pop();
                foreach (string depGuid in current.DirectDependencies)
                {
                    if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                        continue;

                    if (assetToPackage.TryGetValue(depGuid, out PlannedPackage depPkg))
                    {
                        if (!ReferenceEquals(depPkg, pkg) && !depPkg.IsResident)
                            return false;
                    }

                    if (visited.Add(depGuid))
                        stack.Push(depNode);
                }
            }

            return true;
        }

        private static void RebuildPackageDependencies(
            Dictionary<string, PlannedPackage> packageByName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            foreach (PlannedPackage pkg in packageByName.Values)
                pkg.DirectDependencies.Clear();

            foreach (PlannedPackage pkg in packageByName.Values)
            {
                if (pkg.PackageType == VFSPackageType.RawFile)
                    continue;

                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var stack = new Stack<VFSBuildAssetNode>();
                for (int i = 0; i < pkg.Assets.Count; i++)
                {
                    visited.Add(pkg.Assets[i].Guid);
                    stack.Push(pkg.Assets[i]);
                }

                while (stack.Count > 0)
                {
                    VFSBuildAssetNode current = stack.Pop();
                    foreach (string depGuid in current.DirectDependencies)
                    {
                        if (assetToPackage.TryGetValue(depGuid, out PlannedPackage depPkg))
                        {
                            if (!ReferenceEquals(depPkg, pkg))
                                pkg.DirectDependencies.Add(depPkg.PackageName);
                            continue;
                        }

                        if (visited.Add(depGuid) && graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                            stack.Push(depNode);
                    }
                }
            }
        }

        /// <summary>
        /// 使用 Tarjan 强连通分量（SCC）算法检测真实资产级循环引用（如 PrefabA <-> PrefabB 互引），
        /// 将同一互引环内的普通资产自动合并到同一个包，并输出不可拆分的 SCC 映射供后续包级破环保持真环完整。
        /// </summary>
        private static int MergeTrueAssetCycles(
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> packageByName,
            Dictionary<string, PlannedPackage> assetToPackage,
            Func<string, VFSPackageType, string, bool, PlannedPackage> getOrCreatePackage,
            Action<VFSBuildAssetNode, PlannedPackage> assignAsset,
            out Dictionary<string, List<VFSBuildAssetNode>> sccByAssetGuid)
        {
            sccByAssetGuid = new Dictionary<string, List<VFSBuildAssetNode>>(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lowlink = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            var sccs = new List<List<VFSBuildAssetNode>>();

            bool IsMergeableAsset(VFSBuildAssetNode n) =>
                n != null && n.Category == VFSBuildAssetCategory.Asset;

            void StrongConnect(string guid)
            {
                indices[guid] = index;
                lowlink[guid] = index;
                index++;
                stack.Push(guid);
                onStack.Add(guid);

                if (graph.TryGetValue(guid, out VFSBuildAssetNode node))
                {
                    foreach (string depGuid in node.DirectDependencies)
                    {
                        if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode) || !IsMergeableAsset(depNode))
                            continue;

                        if (!indices.ContainsKey(depGuid))
                        {
                            StrongConnect(depGuid);
                            lowlink[guid] = Math.Min(lowlink[guid], lowlink[depGuid]);
                        }
                        else if (onStack.Contains(depGuid))
                        {
                            lowlink[guid] = Math.Min(lowlink[guid], indices[depGuid]);
                        }
                    }
                }

                if (lowlink[guid] == indices[guid])
                {
                    var component = new List<VFSBuildAssetNode>();
                    while (true)
                    {
                        string w = stack.Pop();
                        onStack.Remove(w);
                        if (graph.TryGetValue(w, out VFSBuildAssetNode wNode))
                            component.Add(wNode);
                        if (string.Equals(w, guid, StringComparison.OrdinalIgnoreCase))
                            break;
                    }

                    if (component.Count >= 2)
                        sccs.Add(component);
                }
            }

            foreach (VFSBuildAssetNode node in graph.Values.OrderBy(n => n.Guid, StringComparer.OrdinalIgnoreCase))
            {
                if (IsMergeableAsset(node) && !indices.ContainsKey(node.Guid))
                    StrongConnect(node.Guid);
            }

            int mergedCycleCount = 0;
            for (int i = 0; i < sccs.Count; i++)
            {
                List<VFSBuildAssetNode> comp = sccs[i];
                comp.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));

                for (int a = 0; a < comp.Count; a++)
                    sccByAssetGuid[comp[a].Guid] = comp;

                // 若环内资产尚未全部在同一包，则统一合入确定性包名（优先复用环内已分配的非默认合包，否则新建 cycle_merged_<首个GUID>）
                PlannedPackage targetPkg = null;
                var distinctAssigned = new HashSet<PlannedPackage>();
                for (int a = 0; a < comp.Count; a++)
                {
                    if (assetToPackage.TryGetValue(comp[a].Guid, out PlannedPackage existing) && !existing.IsResident)
                        distinctAssigned.Add(existing);
                }

                if (distinctAssigned.Count == 1)
                {
                    foreach (PlannedPackage p in distinctAssigned)
                        targetPkg = p;
                    // 若环内同时包含隐式资产，将隐式资产一并收入该包即可
                    for (int a = 0; a < comp.Count; a++)
                        assignAsset(comp[a], targetPkg);
                    mergedCycleCount++;
                    continue;
                }

                string mergedName = $"cycle_merged_{comp[0].Guid.ToLowerInvariant()}";
                targetPkg = getOrCreatePackage(mergedName, VFSPackageType.AssetBundle, "AssetCycleMerged", false);
                for (int a = 0; a < comp.Count; a++)
                    assignAsset(comp[a], targetPkg);

                // 清理被抽空的旧单资产包
                foreach (PlannedPackage oldPkg in distinctAssigned)
                {
                    if (oldPkg.Assets.Count == 0)
                        packageByName.Remove(oldPkg.PackageName);
                }

                mergedCycleCount++;
            }

            return mergedCycleCount;
        }

        private static void PopulateInlinedImplicitAssets(
            Dictionary<string, PlannedPackage> packageByName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            foreach (PlannedPackage pkg in packageByName.Values)
            {
                pkg.InlinedImplicitAssets.Clear();
                if (pkg.PackageType == VFSPackageType.RawFile)
                    continue;

                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var stack = new Stack<VFSBuildAssetNode>();
                for (int i = 0; i < pkg.Assets.Count; i++)
                {
                    visited.Add(pkg.Assets[i].Guid);
                    stack.Push(pkg.Assets[i]);
                }

                while (stack.Count > 0)
                {
                    VFSBuildAssetNode current = stack.Pop();
                    foreach (string depGuid in current.DirectDependencies)
                    {
                        if (!visited.Add(depGuid))
                            continue;
                        if (assetToPackage.ContainsKey(depGuid))
                            continue;
                        if (!graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                            continue;
                        if (depNode.Category == VFSBuildAssetCategory.CustomShader ||
                            depNode.Category == VFSBuildAssetCategory.RawFile)
                            continue;

                        pkg.InlinedImplicitAssets.Add(depNode);
                        stack.Push(depNode);
                    }
                }

                pkg.InlinedImplicitAssets.Sort((a, b) => string.Compare(a.UnityAssetPath, b.UnityAssetPath, StringComparison.OrdinalIgnoreCase));
            }
        }

        private sealed class AtomicAssetUnit
        {
            public readonly string UnitKey;
            public readonly List<VFSBuildAssetNode> Assets;
            public readonly ulong MaxAssetBytes;

            public AtomicAssetUnit(List<VFSBuildAssetNode> assets)
            {
                Assets = assets;
                UnitKey = assets[0].Guid;
                ulong maxBytes = 0;
                for (int i = 0; i < assets.Count; i++)
                {
                    if (assets[i].FileSizeBytes > maxBytes)
                        maxBytes = assets[i].FileSizeBytes;
                }
                MaxAssetBytes = maxBytes;
            }
        }

        /// <summary>
        /// 检测并打破包级循环依赖（以 Tarjan 强连通分量 SCC 为不可拆分的最小原子单位）：
        /// 1. 严禁拆分常驻包与单 SCC 单元包（杜绝撕裂已合并的真实资产互引环）；
        /// 2. 优先拆出环内聚合包中仅引发回边的部分原子单元；
        /// 3. 若出现“交错全依赖环”（包内所有原子单元均指向下一个包），兜底拆出单个体积最大的肇事原子单元；
        /// 4. 破环结束后强制校验终态 DAG，若仍残留环则直接抛异常阻断构建。
        /// </summary>
        private static int BreakDependencyCycles(
            Dictionary<string, PlannedPackage> packageByName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage,
            Dictionary<string, List<VFSBuildAssetNode>> sccByAssetGuid)
        {
            int brokenCount = 0;
            int maxIterations = Math.Max(256, assetToPackage.Count * 2);

            for (int iter = 0; iter < maxIterations; iter++)
            {
                if (!TryFindCycle(packageByName, out List<string> cyclePackages))
                    break;

                bool splitPerformed = false;

                // 优先：局部拆分（在环内挑出包含最大肇事单元的聚合包，拆出其引发 pkg -> nextPkg 的肇事原子单元）
                PlannedPackage bestPartialPkg = null;
                List<AtomicAssetUnit> bestPartialCulprits = null;
                ulong bestPartialMaxBytes = 0;

                for (int i = 0; i < cyclePackages.Count; i++)
                {
                    string pkgName = cyclePackages[i];
                    string nextPkgName = cyclePackages[(i + 1) % cyclePackages.Count];
                    PlannedPackage pkg = packageByName[pkgName];
                    if (pkg.IsResident)
                        continue;

                    List<AtomicAssetUnit> units = CollectPackageUnits(pkg, sccByAssetGuid);
                    if (units.Count <= 1)
                        continue;

                    var culpritUnits = new List<AtomicAssetUnit>();
                    ulong maxCulpritBytes = 0;
                    for (int u = 0; u < units.Count; u++)
                    {
                        if (UnitDependsOnPackage(units[u], nextPkgName, graph, assetToPackage))
                        {
                            culpritUnits.Add(units[u]);
                            if (units[u].MaxAssetBytes > maxCulpritBytes)
                                maxCulpritBytes = units[u].MaxAssetBytes;
                        }
                    }

                    if (culpritUnits.Count > 0 && culpritUnits.Count < units.Count)
                    {
                        if (bestPartialPkg == null ||
                            maxCulpritBytes > bestPartialMaxBytes ||
                            (maxCulpritBytes == bestPartialMaxBytes &&
                             string.Compare(pkg.PackageName, bestPartialPkg.PackageName, StringComparison.OrdinalIgnoreCase) < 0))
                        {
                            bestPartialPkg = pkg;
                            bestPartialCulprits = culpritUnits;
                            bestPartialMaxBytes = maxCulpritBytes;
                        }
                    }
                }

                if (bestPartialPkg != null)
                {
                    // 优先将体积最大的肇事原子单元排在前面拆出，兼顾均匀分包与确定性
                    bestPartialCulprits.Sort((a, b) =>
                    {
                        int cmp = b.MaxAssetBytes.CompareTo(a.MaxAssetBytes);
                        return cmp != 0 ? cmp : string.Compare(a.UnitKey, b.UnitKey, StringComparison.OrdinalIgnoreCase);
                    });
                    IsolateCycleUnits(bestPartialPkg, bestPartialCulprits, packageByName, assetToPackage);
                    brokenCount++;
                    splitPerformed = true;
                }

                // 兜底：若环内每个多单元包的所有原子单元都指向下一个包（交错全依赖环），挑出单个体积最大的肇事原子单元整体拆出
                if (!splitPerformed)
                {
                    PlannedPackage bestPkg = null;
                    AtomicAssetUnit largestCulprit = null;

                    for (int i = 0; i < cyclePackages.Count; i++)
                    {
                        string pkgName = cyclePackages[i];
                        string nextPkgName = cyclePackages[(i + 1) % cyclePackages.Count];
                        PlannedPackage pkg = packageByName[pkgName];
                        if (pkg.IsResident)
                            continue;

                        List<AtomicAssetUnit> units = CollectPackageUnits(pkg, sccByAssetGuid);
                        if (units.Count <= 1)
                            continue;

                        for (int u = 0; u < units.Count; u++)
                        {
                            AtomicAssetUnit candidate = units[u];
                            if (!UnitDependsOnPackage(candidate, nextPkgName, graph, assetToPackage))
                                continue;

                            if (largestCulprit == null ||
                                candidate.MaxAssetBytes > largestCulprit.MaxAssetBytes ||
                                (candidate.MaxAssetBytes == largestCulprit.MaxAssetBytes &&
                                 string.Compare(candidate.UnitKey, largestCulprit.UnitKey, StringComparison.OrdinalIgnoreCase) < 0))
                            {
                                bestPkg = pkg;
                                largestCulprit = candidate;
                            }
                        }
                    }

                    if (bestPkg != null && largestCulprit != null)
                    {
                        IsolateCycleUnits(bestPkg, new List<AtomicAssetUnit> { largestCulprit }, packageByName, assetToPackage);
                        brokenCount++;
                        splitPerformed = true;
                    }
                }

                if (!splitPerformed)
                    break;

                RebuildPackageDependencies(packageByName, graph, assetToPackage);
            }

            // 终态强制 DAG 门禁：无论何种原因退出循环，若仍存在残环必须立刻报错阻断，绝不静默输出带环计划
            if (TryFindCycle(packageByName, out List<string> remainingCycle))
            {
                string cycleChain = string.Join(" -> ", remainingCycle) + " -> " + remainingCycle[0];
                throw new InvalidOperationException($"自动分包破环后仍存在无法消除的包级循环依赖: {cycleChain}");
            }

            return brokenCount;
        }

        private static List<AtomicAssetUnit> CollectPackageUnits(
            PlannedPackage pkg,
            Dictionary<string, List<VFSBuildAssetNode>> sccByAssetGuid)
        {
            var units = new List<AtomicAssetUnit>();
            var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pkgGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pkg.Assets.Count; i++)
                pkgGuids.Add(pkg.Assets[i].Guid);

            for (int i = 0; i < pkg.Assets.Count; i++)
            {
                VFSBuildAssetNode asset = pkg.Assets[i];
                if (!handled.Add(asset.Guid))
                    continue;

                if (sccByAssetGuid != null && sccByAssetGuid.TryGetValue(asset.Guid, out List<VFSBuildAssetNode> sccGroup))
                {
                    var memberList = new List<VFSBuildAssetNode>(sccGroup.Count);
                    for (int m = 0; m < sccGroup.Count; m++)
                    {
                        if (pkgGuids.Contains(sccGroup[m].Guid))
                        {
                            handled.Add(sccGroup[m].Guid);
                            memberList.Add(sccGroup[m]);
                        }
                    }
                    if (memberList.Count > 0)
                    {
                        memberList.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));
                        units.Add(new AtomicAssetUnit(memberList));
                    }
                }
                else
                {
                    units.Add(new AtomicAssetUnit(new List<VFSBuildAssetNode> { asset }));
                }
            }

            units.Sort((a, b) => string.Compare(a.UnitKey, b.UnitKey, StringComparison.OrdinalIgnoreCase));
            return units;
        }

        private static bool UnitDependsOnPackage(
            AtomicAssetUnit unit,
            string targetPackageName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            for (int i = 0; i < unit.Assets.Count; i++)
            {
                if (AssetDependsOnPackage(unit.Assets[i], targetPackageName, graph, assetToPackage))
                    return true;
            }
            return false;
        }

        private static void IsolateCycleUnits(
            PlannedPackage sourcePkg,
            List<AtomicAssetUnit> unitsToIsolate,
            Dictionary<string, PlannedPackage> packageByName,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            for (int u = 0; u < unitsToIsolate.Count; u++)
            {
                AtomicAssetUnit unit = unitsToIsolate[u];
                string isolatedName = unit.Assets.Count == 1
                    ? $"shared_acyclic_{unit.UnitKey.ToLowerInvariant()}"
                    : $"cycle_acyclic_{unit.UnitKey.ToLowerInvariant()}";
                if (!packageByName.TryGetValue(isolatedName, out PlannedPackage isolated))
                {
                    isolated = new PlannedPackage(isolatedName, VFSPackageType.AssetBundle, "CycleBroken");
                    packageByName.Add(isolatedName, isolated);
                }

                for (int a = 0; a < unit.Assets.Count; a++)
                {
                    VFSBuildAssetNode asset = unit.Assets[a];
                    sourcePkg.Assets.Remove(asset);
                    if (!isolated.Assets.Contains(asset))
                        isolated.Assets.Add(asset);
                    assetToPackage[asset.Guid] = isolated;
                }
            }
        }

        private static bool AssetDependsOnPackage(
            VFSBuildAssetNode root,
            string targetPackageName,
            IReadOnlyDictionary<string, VFSBuildAssetNode> graph,
            Dictionary<string, PlannedPackage> assetToPackage)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.Guid };
            var stack = new Stack<VFSBuildAssetNode>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                VFSBuildAssetNode current = stack.Pop();
                foreach (string depGuid in current.DirectDependencies)
                {
                    if (assetToPackage.TryGetValue(depGuid, out PlannedPackage depPkg))
                    {
                        if (string.Equals(depPkg.PackageName, targetPackageName, StringComparison.OrdinalIgnoreCase))
                            return true;
                        continue;
                    }
                    if (visited.Add(depGuid) && graph.TryGetValue(depGuid, out VFSBuildAssetNode depNode))
                        stack.Push(depNode);
                }
            }

            return false;
        }

        private static bool TryFindCycle(Dictionary<string, PlannedPackage> packageByName, out List<string> cycle)
        {
            var color = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=未访问, 1=访问中, 2=已完成
            var path = new List<string>();
            var sortedNames = new List<string>(packageByName.Keys);
            sortedNames.Sort(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < sortedNames.Count; i++)
            {
                string name = sortedNames[i];
                if (color.TryGetValue(name, out int state) && state != 0)
                    continue;

                if (DfsFindCycle(name, packageByName, color, path, out cycle))
                    return true;
            }

            cycle = null;
            return false;
        }

        private static bool DfsFindCycle(
            string current,
            Dictionary<string, PlannedPackage> packageByName,
            Dictionary<string, int> color,
            List<string> path,
            out List<string> cycle)
        {
            color[current] = 1;
            path.Add(current);

            if (packageByName.TryGetValue(current, out PlannedPackage pkg) && pkg.DirectDependencies.Count > 0)
            {
                var sortedDeps = new List<string>(pkg.DirectDependencies);
                sortedDeps.Sort(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < sortedDeps.Count; i++)
                {
                    string dep = sortedDeps[i];
                    if (!packageByName.ContainsKey(dep))
                        continue;

                    color.TryGetValue(dep, out int depState);
                    if (depState == 1)
                    {
                        int startIdx = path.FindIndex(p => string.Equals(p, dep, StringComparison.OrdinalIgnoreCase));
                        cycle = path.GetRange(startIdx, path.Count - startIdx);
                        return true;
                    }

                    if (depState == 0 && DfsFindCycle(dep, packageByName, color, path, out cycle))
                        return true;
                }
            }

            path.RemoveAt(path.Count - 1);
            color[current] = 2;
            cycle = null;
            return false;
        }
    }
}
