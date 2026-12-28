using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS「依赖与分包分析」页签面板：
    /// - 顶部精简工具栏（试算分析、带计数分类筛选、支持搜单资产归属的搜索框、统计/告警折叠开关）
    /// - 紧凑 KPI 摘要条 + 可折叠分类统计（点击联动筛选）与体积区间柱状条 + 限高强引用告警列表
    /// - 主从上下可拖动分栏：上方 MultiColumnHeader 可排序多列表格，下方详情三子页签（包含资产 Ping / 直接依赖跳转 / 被谁依赖反向跳转）
    /// </summary>
    internal sealed class VFSAnalysisPanel
    {
        private enum FilterCategory
        {
            All = 0,
            SharedAll = 1,
            SharedLarge = 2,
            SharedDir = 3,
            TinyLeafBucket = 4,
            ExplicitOrMerge = 5,
            Scene = 6,
            SceneExclusive = 7,
            RawFile = 8,
            ResidentOrCycle = 9
        }

        private enum DetailTab
        {
            Assets = 0,
            DirectDeps = 1,
            ReverseDeps = 2
        }

        private enum DetailAssetSortMode
        {
            SizeDesc = 0,
            SizeAsc = 1,
            PathAsc = 2,
            TypeThenSizeDesc = 3
        }

        private enum DetailDepSortMode
        {
            SizeDesc = 0,
            SizeAsc = 1,
            NameAsc = 2,
            CategoryThenSizeDesc = 3
        }

        private enum AssetTypeGroup : byte
        {
            Texture = 0,
            Model = 1,
            Material = 2,
            Prefab = 3,
            Animation = 4,
            Audio = 5,
            Scene = 6,
            Shader = 7,
            Video = 8,
            Other = 9
        }

        private sealed class AssetTypeSummary
        {
            public AssetTypeGroup Group;
            public string Label;
            public int PrimaryCount;
            public int InlinedCount;
            public int TotalCount => PrimaryCount + InlinedCount;
            public ulong PrimaryBytes;
            public ulong InlinedBytes;
            public ulong TotalBytes => PrimaryBytes + InlinedBytes;
            public float Percent;
            public string ChipText;
            public string Tooltip;
        }

        private sealed class DetailViewCache
        {
            public PackageRowModel Package;
            public DetailAssetSortMode AssetSortMode;
            public AssetTypeGroup? AssetTypeFilter;
            public DetailDepSortMode DepSortMode;

            public readonly List<AssetTypeSummary> TypeSummaries = new List<AssetTypeSummary>();
            public readonly Dictionary<AssetTypeGroup, int> TypeRankByVolume = new Dictionary<AssetTypeGroup, int>();
            public readonly List<VFSBuildAssetNode> FilteredPrimaryAssets = new List<VFSBuildAssetNode>();
            public readonly List<VFSBuildAssetNode> FilteredInlinedAssets = new List<VFSBuildAssetNode>();
            public ulong FilteredPrimaryBytes;
            public ulong FilteredInlinedBytes;
            public readonly List<string> SortedDirectDeps = new List<string>();
            public readonly List<string> SortedReverseDeps = new List<string>();
        }

        private static readonly string[] AssetSortLabels =
        {
            "排序: 体积 ↓",
            "排序: 体积 ↑",
            "排序: 路径 A-Z",
            "排序: 类型+体积 ↓"
        };

        private static readonly string[] DepSortLabels =
        {
            "排序: 体积 ↓",
            "排序: 体积 ↑",
            "排序: 名称 A-Z",
            "排序: 分组+体积 ↓"
        };

        private static readonly Dictionary<string, AssetTypeGroup> ExtensionToTypeGroup =
            new Dictionary<string, AssetTypeGroup>(StringComparer.OrdinalIgnoreCase)
            {
                // 贴图 / 光照图
                { ".png", AssetTypeGroup.Texture },
                { ".jpg", AssetTypeGroup.Texture },
                { ".jpeg", AssetTypeGroup.Texture },
                { ".tga", AssetTypeGroup.Texture },
                { ".psd", AssetTypeGroup.Texture },
                { ".psb", AssetTypeGroup.Texture },
                { ".tif", AssetTypeGroup.Texture },
                { ".tiff", AssetTypeGroup.Texture },
                { ".bmp", AssetTypeGroup.Texture },
                { ".gif", AssetTypeGroup.Texture },
                { ".exr", AssetTypeGroup.Texture },
                { ".hdr", AssetTypeGroup.Texture },
                { ".dds", AssetTypeGroup.Texture },
                { ".ktx", AssetTypeGroup.Texture },
                { ".webp", AssetTypeGroup.Texture },
                { ".cubemap", AssetTypeGroup.Texture },
                { ".rendertexture", AssetTypeGroup.Texture },
                // 模型 / 网格
                { ".fbx", AssetTypeGroup.Model },
                { ".obj", AssetTypeGroup.Model },
                { ".dae", AssetTypeGroup.Model },
                { ".3ds", AssetTypeGroup.Model },
                { ".dxf", AssetTypeGroup.Model },
                { ".max", AssetTypeGroup.Model },
                { ".mb", AssetTypeGroup.Model },
                { ".ma", AssetTypeGroup.Model },
                { ".blend", AssetTypeGroup.Model },
                { ".mesh", AssetTypeGroup.Model },
                { ".gltf", AssetTypeGroup.Model },
                { ".glb", AssetTypeGroup.Model },
                // 材质
                { ".mat", AssetTypeGroup.Material },
                { ".physicmaterial", AssetTypeGroup.Material },
                { ".physicsmaterial2d", AssetTypeGroup.Material },
                // 预制体
                { ".prefab", AssetTypeGroup.Prefab },
                // 动画 / 时间轴
                { ".anim", AssetTypeGroup.Animation },
                { ".controller", AssetTypeGroup.Animation },
                { ".overridecontroller", AssetTypeGroup.Animation },
                { ".mask", AssetTypeGroup.Animation },
                { ".playable", AssetTypeGroup.Animation },
                { ".timeline", AssetTypeGroup.Animation },
                // 音频
                { ".wav", AssetTypeGroup.Audio },
                { ".mp3", AssetTypeGroup.Audio },
                { ".ogg", AssetTypeGroup.Audio },
                { ".aiff", AssetTypeGroup.Audio },
                { ".aif", AssetTypeGroup.Audio },
                { ".flac", AssetTypeGroup.Audio },
                { ".mod", AssetTypeGroup.Audio },
                { ".it", AssetTypeGroup.Audio },
                { ".s3m", AssetTypeGroup.Audio },
                { ".xm", AssetTypeGroup.Audio },
                { ".mixer", AssetTypeGroup.Audio },
                // 场景
                { ".unity", AssetTypeGroup.Scene },
                // Shader
                { ".shader", AssetTypeGroup.Shader },
                { ".shadergraph", AssetTypeGroup.Shader },
                { ".shadersubgraph", AssetTypeGroup.Shader },
                { ".compute", AssetTypeGroup.Shader },
                { ".shadervariants", AssetTypeGroup.Shader },
                // 视频
                { ".mp4", AssetTypeGroup.Video },
                { ".mov", AssetTypeGroup.Video },
                { ".webm", AssetTypeGroup.Video },
                { ".avi", AssetTypeGroup.Video },
                { ".m4v", AssetTypeGroup.Video },
                { ".ogv", AssetTypeGroup.Video }
            };

        private sealed class PackageRowModel
        {
            public PlannedPackage Package;
            public string DisplayTitle;
            public string CategoryShortLabel;
            public Color CategoryColor;
            public FilterCategory PrimaryCategory;
            public bool IsShared;
            public bool IsResidentOrCycle;
            public int PrimaryAssetCount;
            public int InlinedAssetCount;
            public int TotalAssetCount => PrimaryAssetCount + InlinedAssetCount;
            public List<string> DirectDeps = new List<string>();
            public List<string> ReverseDeps = new List<string>();
            public Texture Icon;
        }

        private struct SizeBand
        {
            public string Label;
            public ulong MinBytes;
            public ulong MaxBytes;
            public int Count;
            public ulong Bytes;
            public int[] SegmentCounts;
            public ulong[] SegmentBytes;
            public string Tooltip;
        }

        private sealed class AnalysisSnapshot
        {
            public VFSGroupingResult Result;
            public DateTime AnalyzedAtLocal;
            public List<PackageRowModel> Rows = new List<PackageRowModel>();
            public Dictionary<string, PackageRowModel> RowByName = new Dictionary<string, PackageRowModel>(StringComparer.OrdinalIgnoreCase);

            public int TotalPackageCount;
            public ulong TotalSourceBytes;
            public int SharedCount;
            public ulong SharedBytes;

            public int[] CategoryCounts = new int[10];
            public ulong[] CategoryBytes = new ulong[10];
            public string[] CategoryDropdownLabels = new string[10];

            public SizeBand[] SizeBands;

            public static AnalysisSnapshot Build(VFSGroupingResult result)
            {
                var snap = new AnalysisSnapshot
                {
                    Result = result,
                    AnalyzedAtLocal = DateTime.Now,
                    TotalPackageCount = result.Packages.Count,
                    SizeBands = CreateEmptyBands()
                };

                var reverseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < result.Packages.Count; i++)
                {
                    PlannedPackage pkg = result.Packages[i];
                    foreach (string dep in pkg.DirectDependencies)
                    {
                        if (!reverseMap.TryGetValue(dep, out List<string> list))
                        {
                            list = new List<string>();
                            reverseMap.Add(dep, list);
                        }
                        list.Add(pkg.PackageName);
                    }
                }

                for (int i = 0; i < result.Packages.Count; i++)
                {
                    PlannedPackage pkg = result.Packages[i];
                    ulong bytes = pkg.EstimatedSourceBytes;
                    snap.TotalSourceBytes += bytes;

                    PackageRowModel row = CreateRowModel(pkg);
                    snap.Rows.Add(row);
                    snap.RowByName[pkg.PackageName] = row;
                    AddToBands(snap.SizeBands, bytes, ClassifyBandSegment(row));

                    snap.CategoryCounts[(int)FilterCategory.All]++;
                    snap.CategoryBytes[(int)FilterCategory.All] += bytes;

                    snap.CategoryCounts[(int)row.PrimaryCategory]++;
                    snap.CategoryBytes[(int)row.PrimaryCategory] += bytes;

                    if (row.IsShared)
                    {
                        snap.SharedCount++;
                        snap.SharedBytes += bytes;
                        snap.CategoryCounts[(int)FilterCategory.SharedAll]++;
                        snap.CategoryBytes[(int)FilterCategory.SharedAll] += bytes;
                    }

                    if (row.IsResidentOrCycle && row.PrimaryCategory != FilterCategory.ResidentOrCycle)
                    {
                        snap.CategoryCounts[(int)FilterCategory.ResidentOrCycle]++;
                        snap.CategoryBytes[(int)FilterCategory.ResidentOrCycle] += bytes;
                    }
                }

                FinalizeBandTooltips(snap.SizeBands);

                for (int i = 0; i < snap.Rows.Count; i++)
                {
                    PackageRowModel row = snap.Rows[i];
                    row.DirectDeps = row.Package.DirectDependencies
                        .OrderByDescending(d => snap.RowByName.TryGetValue(d, out PackageRowModel m) ? m.Package.EstimatedSourceBytes : 0UL)
                        .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (reverseMap.TryGetValue(row.Package.PackageName, out List<string> rev))
                    {
                        row.ReverseDeps = rev
                            .OrderByDescending(d => snap.RowByName.TryGetValue(d, out PackageRowModel m) ? m.Package.EstimatedSourceBytes : 0UL)
                            .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                }

                // 注意：Unity EditorGUILayout.Popup 会把选项中的 '/' 解析为二级子菜单分隔符，此处避免使用 '/'
                snap.CategoryDropdownLabels[(int)FilterCategory.All] = $"全部包 ({snap.CategoryCounts[(int)FilterCategory.All]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.SharedAll] = $"共享包 ({snap.CategoryCounts[(int)FilterCategory.SharedAll]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.SharedLarge] = $"SharedLarge ≥2MB ({snap.CategoryCounts[(int)FilterCategory.SharedLarge]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.SharedDir] = $"SharedDir 物理目录 ({snap.CategoryCounts[(int)FilterCategory.SharedDir]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.TinyLeafBucket] = $"TinyLeaf 8桶 ({snap.CategoryCounts[(int)FilterCategory.TinyLeafBucket]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.ExplicitOrMerge] = $"Explicit + Merge ({snap.CategoryCounts[(int)FilterCategory.ExplicitOrMerge]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.Scene] = $"Scene ({snap.CategoryCounts[(int)FilterCategory.Scene]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.SceneExclusive] = $"场景独占拆包 ({snap.CategoryCounts[(int)FilterCategory.SceneExclusive]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.RawFile] = $"RawFile ({snap.CategoryCounts[(int)FilterCategory.RawFile]})";
                snap.CategoryDropdownLabels[(int)FilterCategory.ResidentOrCycle] = $"常驻 + 环路 ({snap.CategoryCounts[(int)FilterCategory.ResidentOrCycle]})";

                return snap;
            }

            private static PackageRowModel CreateRowModel(PlannedPackage pkg)
            {
                bool isDark = EditorGUIUtility.isProSkin;
                string tag = pkg.GroupingTag ?? string.Empty;

                FilterCategory primaryCat;
                string shortLabel;
                Color color;
                bool isShared = false;
                bool isResOrCycle = pkg.IsResident || tag == "AssetCycleMerged" || tag == "CycleBroken";

                if (pkg.PackageType == VFSPackageType.SceneBundle)
                {
                    primaryCat = FilterCategory.Scene;
                    shortLabel = "Scene";
                    color = isDark ? new Color(0.50f, 0.82f, 1.00f) : new Color(0.10f, 0.45f, 0.72f);
                }
                else if (pkg.PackageType == VFSPackageType.RawFile)
                {
                    primaryCat = FilterCategory.RawFile;
                    shortLabel = "RawFile";
                    color = isDark ? new Color(0.95f, 0.76f, 0.36f) : new Color(0.70f, 0.44f, 0.05f);
                }
                else if (pkg.IsResident)
                {
                    primaryCat = FilterCategory.ResidentOrCycle;
                    shortLabel = "Resident";
                    color = isDark ? new Color(0.78f, 0.58f, 1.00f) : new Color(0.48f, 0.22f, 0.78f);
                }
                else if (tag == "ExplicitAsset")
                {
                    primaryCat = FilterCategory.ExplicitOrMerge;
                    shortLabel = "Explicit";
                    color = isDark ? new Color(0.54f, 0.88f, 0.56f) : new Color(0.14f, 0.55f, 0.20f);
                }
                else if (tag.StartsWith("FolderMerge:", StringComparison.Ordinal))
                {
                    primaryCat = FilterCategory.ExplicitOrMerge;
                    shortLabel = "Merge";
                    color = isDark ? new Color(0.36f, 0.86f, 0.76f) : new Color(0.08f, 0.52f, 0.45f);
                }
                else if (tag.StartsWith("SceneExclLarge:", StringComparison.Ordinal))
                {
                    primaryCat = FilterCategory.SceneExclusive;
                    shortLabel = "SceneLarge";
                    color = isDark ? new Color(0.42f, 0.84f, 0.94f) : new Color(0.08f, 0.50f, 0.68f);
                }
                else if (tag.StartsWith("SceneExclDir:", StringComparison.Ordinal))
                {
                    primaryCat = FilterCategory.SceneExclusive;
                    shortLabel = "SceneDir";
                    color = isDark ? new Color(0.38f, 0.78f, 0.90f) : new Color(0.10f, 0.46f, 0.64f);
                }
                else if (tag.StartsWith("SceneExclBucket:", StringComparison.Ordinal))
                {
                    primaryCat = FilterCategory.SceneExclusive;
                    shortLabel = "SceneBucket";
                    color = isDark ? new Color(0.46f, 0.74f, 0.92f) : new Color(0.14f, 0.44f, 0.66f);
                }
                else
                {
                    isShared = true;
                    if (tag == "SharedLarge")
                    {
                        primaryCat = FilterCategory.SharedLarge;
                        shortLabel = "Shared ≥2M";
                        color = isDark ? new Color(1.00f, 0.60f, 0.42f) : new Color(0.76f, 0.30f, 0.12f);
                    }
                    else if (tag.StartsWith("SharedDir:", StringComparison.Ordinal))
                    {
                        primaryCat = FilterCategory.SharedDir;
                        shortLabel = "SharedDir";
                        color = isDark ? new Color(0.62f, 0.76f, 0.96f) : new Color(0.18f, 0.40f, 0.72f);
                    }
                    else if (tag == "SharedTinyLeafBucket")
                    {
                        primaryCat = FilterCategory.TinyLeafBucket;
                        shortLabel = "TinyBucket";
                        color = isDark ? new Color(0.72f, 0.82f, 0.62f) : new Color(0.35f, 0.50f, 0.20f);
                    }
                    else
                    {
                        primaryCat = FilterCategory.ResidentOrCycle;
                        shortLabel = tag == "AssetCycleMerged" ? "CycleMerge" : "CycleBreak";
                        color = isDark ? new Color(1.00f, 0.52f, 0.58f) : new Color(0.76f, 0.18f, 0.26f);
                    }
                }

                return new PackageRowModel
                {
                    Package = pkg,
                    DisplayTitle = BuildReadableTitle(pkg),
                    CategoryShortLabel = shortLabel,
                    CategoryColor = color,
                    PrimaryCategory = primaryCat,
                    IsShared = isShared,
                    IsResidentOrCycle = isResOrCycle,
                    PrimaryAssetCount = pkg.Assets.Count,
                    InlinedAssetCount = pkg.InlinedImplicitAssets.Count,
                    Icon = ResolvePackageIcon(pkg)
                };
            }

            private static string BuildReadableTitle(PlannedPackage pkg)
            {
                string tag = pkg.GroupingTag ?? string.Empty;
                if (pkg.IsResident)
                    return pkg.PackageName;

                if (tag.StartsWith("FolderMerge:", StringComparison.Ordinal))
                {
                    string folder = tag.Substring("FolderMerge:".Length);
                    int slash = folder.LastIndexOf('/');
                    return slash >= 0 ? folder.Substring(slash + 1) : folder;
                }

                if (tag.StartsWith("SharedDir:", StringComparison.Ordinal))
                {
                    string dir = tag.Substring("SharedDir:".Length).TrimEnd('/');
                    string[] parts = dir.Split('/');
                    return parts.Length >= 2 ? $"{parts[parts.Length - 2]}/{parts[parts.Length - 1]}" : dir;
                }

                if (tag.StartsWith("SceneExclDir:", StringComparison.Ordinal))
                {
                    string dir = tag.Substring("SceneExclDir:".Length).TrimEnd('/');
                    string[] parts = dir.Split('/');
                    return parts.Length >= 2 ? $"{parts[parts.Length - 2]}/{parts[parts.Length - 1]}" : dir;
                }

                if (tag.StartsWith("SceneExclBucket:", StringComparison.Ordinal))
                {
                    string dir = tag.Substring("SceneExclBucket:".Length).TrimEnd('/');
                    string[] parts = dir.Split('/');
                    string shortDir = parts.Length >= 2 ? $"{parts[parts.Length - 2]}/{parts[parts.Length - 1]}" : dir;
                    int idx = pkg.PackageName.LastIndexOf('_');
                    string suffix = idx >= 0 ? pkg.PackageName.Substring(idx + 1) : pkg.PackageName;
                    return $"{shortDir} #{suffix}";
                }

                if (tag == "SharedTinyLeafBucket")
                {
                    int idx = pkg.PackageName.LastIndexOf('_');
                    string suffix = idx >= 0 ? pkg.PackageName.Substring(idx + 1) : pkg.PackageName;
                    return $"TinyLeaf Bucket #{suffix}";
                }

                if (tag == "AssetCycleMerged" && pkg.Assets.Count > 1)
                {
                    string n0 = Path.GetFileNameWithoutExtension(pkg.Assets[0].UnityAssetPath);
                    string n1 = Path.GetFileNameWithoutExtension(pkg.Assets[1].UnityAssetPath);
                    return pkg.Assets.Count > 2
                        ? $"Cycle ({n0}, {n1} +{pkg.Assets.Count - 2})"
                        : $"Cycle ({n0} ↔ {n1})";
                }

                if (pkg.Assets.Count > 0)
                {
                    VFSBuildAssetNode first = pkg.Assets[0];
                    if (pkg.PackageType == VFSPackageType.RawFile)
                        return Path.GetFileName(first.UnityAssetPath);
                    string name = Path.GetFileNameWithoutExtension(first.UnityAssetPath);
                    if (first.VfsPaths.Count > 1)
                        return $"{name} ({first.VfsPaths.Count} paths)";
                    return name;
                }

                return pkg.PackageName;
            }

            private static Texture ResolvePackageIcon(PlannedPackage pkg)
            {
                if (pkg.PackageType == VFSPackageType.SceneBundle)
                    return EditorGUIUtility.FindTexture("SceneAsset Icon") ?? EditorGUIUtility.FindTexture("d_SceneAsset Icon");
                if (pkg.PackageType == VFSPackageType.RawFile)
                {
                    if (pkg.Assets.Count > 0 && !string.IsNullOrEmpty(pkg.Assets[0].UnityAssetPath))
                        return AssetDatabase.GetCachedIcon(pkg.Assets[0].UnityAssetPath) ?? EditorGUIUtility.FindTexture("DefaultAsset Icon");
                    return EditorGUIUtility.FindTexture("DefaultAsset Icon");
                }
                if (pkg.IsResident)
                    return EditorGUIUtility.FindTexture("Shader Icon") ?? EditorGUIUtility.FindTexture("d_Shader Icon");

                string tag = pkg.GroupingTag ?? string.Empty;
                if (tag.StartsWith("FolderMerge:", StringComparison.Ordinal) ||
                    tag.StartsWith("SharedDir:", StringComparison.Ordinal) ||
                    tag.StartsWith("SceneExclDir:", StringComparison.Ordinal) ||
                    tag.StartsWith("SceneExclBucket:", StringComparison.Ordinal))
                    return EditorGUIUtility.FindTexture("d_Folder Icon") ?? EditorGUIUtility.FindTexture("Folder Icon");

                if (pkg.Assets.Count > 0 && !string.IsNullOrEmpty(pkg.Assets[0].UnityAssetPath))
                    return AssetDatabase.GetCachedIcon(pkg.Assets[0].UnityAssetPath) ?? EditorGUIUtility.FindTexture("Prefab Icon");

                return EditorGUIUtility.FindTexture("Prefab Icon");
            }

            private static SizeBand[] CreateEmptyBands()
            {
                return new[]
                {
                    CreateBand("< 64 KB",      0UL,                    64UL * 1024UL),
                    CreateBand("64KB ~ 512KB", 64UL * 1024UL,          512UL * 1024UL),
                    CreateBand("512KB ~ 2MB",  512UL * 1024UL,         2UL * 1024UL * 1024UL),
                    CreateBand("2MB ~ 8MB",    2UL * 1024UL * 1024UL,  8UL * 1024UL * 1024UL),
                    CreateBand("8MB ~ 32MB",   8UL * 1024UL * 1024UL,  32UL * 1024UL * 1024UL),
                    CreateBand(">= 32MB",      32UL * 1024UL * 1024UL, ulong.MaxValue)
                };
            }

            private static SizeBand CreateBand(string label, ulong minBytes, ulong maxBytes)
            {
                return new SizeBand
                {
                    Label = label,
                    MinBytes = minBytes,
                    MaxBytes = maxBytes,
                    SegmentCounts = new int[4],
                    SegmentBytes = new ulong[4],
                    Tooltip = string.Empty
                };
            }

            private static int ClassifyBandSegment(PackageRowModel row)
            {
                switch (row.PrimaryCategory)
                {
                    case FilterCategory.ExplicitOrMerge: return 0; // 显式
                    case FilterCategory.Scene:
                    case FilterCategory.SceneExclusive:  return 2; // 场景（含场景独占拆包）
                    case FilterCategory.RawFile:         return 3; // Raw
                    default:                             return 1; // 共享/系统
                }
            }

            private static void AddToBands(SizeBand[] bands, ulong bytes, int segmentIndex)
            {
                for (int i = 0; i < bands.Length; i++)
                {
                    if (bytes >= bands[i].MinBytes && bytes < bands[i].MaxBytes)
                    {
                        bands[i].Count++;
                        bands[i].Bytes += bytes;
                        bands[i].SegmentCounts[segmentIndex]++;
                        bands[i].SegmentBytes[segmentIndex] += bytes;
                        return;
                    }
                }
            }

            private static void FinalizeBandTooltips(SizeBand[] bands)
            {
                string[] segNames = { "显式 (Explicit/Merge)", "共享 / 系统", "场景 (Scene)", "RawFile" };
                var sb = new System.Text.StringBuilder(128);
                for (int i = 0; i < bands.Length; i++)
                {
                    sb.Clear();
                    sb.Append(bands[i].Label).Append("：共 ").Append(bands[i].Count).Append(" 包（")
                      .Append(VFSUtility.FormatBytes(bands[i].Bytes)).Append('）');
                    for (int s = 0; s < 4; s++)
                    {
                        if (bands[i].SegmentCounts[s] <= 0)
                            continue;
                        sb.Append('\n').Append("• ").Append(segNames[s]).Append(": ")
                          .Append(bands[i].SegmentCounts[s]).Append(" 包（")
                          .Append(VFSUtility.FormatBytes(bands[i].SegmentBytes[s])).Append('）');
                    }
                    bands[i].Tooltip = sb.ToString();
                }
            }
        }

        private sealed class PackageRowItem : TreeViewItem
        {
            public readonly PackageRowModel Model;

            public PackageRowItem(int id, PackageRowModel model) : base(id, 0, model.DisplayTitle)
            {
                Model = model;
            }
        }

        private sealed class PackageTableTreeView : TreeView
        {
            private readonly List<PackageRowModel> visibleRows = new List<PackageRowModel>();
            private readonly Dictionary<string, int> idByPackageName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly Action<PackageRowModel> onSelectionChanged;

            public ulong FilteredTotalBytes { get; private set; }
            public int VisibleCount => visibleRows.Count;

            private static GUIStyle rightAlignedMiniStyle;
            private static GUIStyle badgeStyle;

            public PackageTableTreeView(
                TreeViewState state,
                MultiColumnHeader header,
                Action<PackageRowModel> onSelectionChanged)
                : base(state, header)
            {
                this.onSelectionChanged = onSelectionChanged;
                rowHeight = 20f;
                showAlternatingRowBackgrounds = true;
                showBorder = true;
                multiColumnHeader.sortingChanged += _ => ApplySortAndReload();
                Reload();
            }

            public void SetFilteredRows(List<PackageRowModel> rows, string preferredSelectedPackageName)
            {
                visibleRows.Clear();
                FilteredTotalBytes = 0UL;
                if (rows != null)
                {
                    visibleRows.AddRange(rows);
                    for (int i = 0; i < rows.Count; i++)
                        FilteredTotalBytes += rows[i].Package.EstimatedSourceBytes;
                }

                ApplySortAndReload();

                if (!string.IsNullOrEmpty(preferredSelectedPackageName) &&
                    idByPackageName.TryGetValue(preferredSelectedPackageName, out int targetId))
                {
                    SetSelection(new[] { targetId }, TreeViewSelectionOptions.RevealAndFrame);
                    onSelectionChanged?.Invoke(FindModelById(targetId));
                }
                else if (visibleRows.Count > 0)
                {
                    SetSelection(new[] { 1 }, TreeViewSelectionOptions.None);
                    onSelectionChanged?.Invoke(FindModelById(1));
                }
                else
                {
                    SetSelection(Array.Empty<int>(), TreeViewSelectionOptions.None);
                    onSelectionChanged?.Invoke(null);
                }
            }

            public bool TrySelectPackage(string packageName)
            {
                if (string.IsNullOrEmpty(packageName) || !idByPackageName.TryGetValue(packageName, out int id))
                    return false;

                SetSelection(new[] { id }, TreeViewSelectionOptions.RevealAndFrame);
                onSelectionChanged?.Invoke(FindModelById(id));
                return true;
            }

            private void ApplySortAndReload()
            {
                int sortedCol = multiColumnHeader.sortedColumnIndex;
                bool asc = sortedCol >= 0 && multiColumnHeader.IsSortedAscending(sortedCol);

                visibleRows.Sort((a, b) =>
                {
                    int cmp;
                    switch (sortedCol)
                    {
                        case 0:
                            cmp = string.Compare(a.DisplayTitle, b.DisplayTitle, StringComparison.OrdinalIgnoreCase);
                            if (cmp == 0) cmp = string.Compare(a.Package.PackageName, b.Package.PackageName, StringComparison.OrdinalIgnoreCase);
                            break;
                        case 1:
                            cmp = string.Compare(a.CategoryShortLabel, b.CategoryShortLabel, StringComparison.OrdinalIgnoreCase);
                            if (cmp == 0) cmp = a.Package.EstimatedSourceBytes.CompareTo(b.Package.EstimatedSourceBytes);
                            break;
                        case 2:
                            cmp = a.TotalAssetCount.CompareTo(b.TotalAssetCount);
                            break;
                        case 3:
                            cmp = a.DirectDeps.Count.CompareTo(b.DirectDeps.Count);
                            if (cmp == 0) cmp = a.ReverseDeps.Count.CompareTo(b.ReverseDeps.Count);
                            break;
                        default:
                            cmp = a.Package.EstimatedSourceBytes.CompareTo(b.Package.EstimatedSourceBytes);
                            break;
                    }

                    if (cmp == 0)
                        cmp = string.Compare(a.Package.PackageName, b.Package.PackageName, StringComparison.OrdinalIgnoreCase);

                    return asc ? cmp : -cmp;
                });

                Reload();
            }

            protected override TreeViewItem BuildRoot()
            {
                idByPackageName.Clear();
                var root = new TreeViewItem(0, -1, "Root") { children = new List<TreeViewItem>(visibleRows.Count) };

                for (int i = 0; i < visibleRows.Count; i++)
                {
                    int id = i + 1;
                    PackageRowModel model = visibleRows[i];
                    idByPackageName[model.Package.PackageName] = id;
                    root.AddChild(new PackageRowItem(id, model));
                }

                return root;
            }

            protected override void SelectionChanged(IList<int> selectedIds)
            {
                if (selectedIds != null && selectedIds.Count > 0)
                    onSelectionChanged?.Invoke(FindModelById(selectedIds[0]));
                else
                    onSelectionChanged?.Invoke(null);
            }

            private PackageRowModel FindModelById(int id)
            {
                return FindItem(id, rootItem) is PackageRowItem item ? item.Model : null;
            }

            protected override void RowGUI(RowGUIArgs args)
            {
                if (!(args.item is PackageRowItem rowItem))
                    return;

                PackageRowModel model = rowItem.Model;
                EnsureStyles();

                int visibleCols = args.GetNumVisibleColumns();
                for (int i = 0; i < visibleCols; i++)
                {
                    Rect cellRect = args.GetCellRect(i);
                    int col = args.GetColumn(i);
                    DrawCell(cellRect, col, model, args.selected);
                }
            }

            private static void DrawCell(Rect rect, int column, PackageRowModel model, bool selected)
            {
                switch (column)
                {
                    case 0:
                    {
                        float x = rect.x + 4f;
                        if (model.Icon != null)
                        {
                            GUI.DrawTexture(new Rect(x, rect.y + 2f, 16f, 16f), model.Icon, ScaleMode.ScaleToFit);
                            x += 20f;
                        }
                        var labelRect = new Rect(x, rect.y + 1f, Mathf.Max(20f, rect.xMax - x - 4f), rect.height - 2f);
                        string title = string.Equals(model.DisplayTitle, model.Package.PackageName, StringComparison.OrdinalIgnoreCase)
                            ? model.DisplayTitle
                            : $"{model.DisplayTitle}   ({model.Package.PackageName})";
                        GUI.Label(labelRect, title, EditorStyles.label);
                        break;
                    }
                    case 1:
                    {
                        Color prev = GUI.color;
                        if (!selected)
                            GUI.color = model.CategoryColor;
                        var tagRect = new Rect(rect.x + 4f, rect.y + 1f, rect.width - 8f, rect.height - 2f);
                        GUI.Label(tagRect, model.CategoryShortLabel, badgeStyle);
                        GUI.color = prev;
                        break;
                    }
                    case 2:
                    {
                        string text = model.InlinedAssetCount > 0
                            ? $"{model.PrimaryAssetCount} (+{model.InlinedAssetCount}内联)"
                            : model.PrimaryAssetCount.ToString();
                        GUI.Label(new Rect(rect.x + 4f, rect.y + 1f, rect.width - 8f, rect.height - 2f), text, rightAlignedMiniStyle);
                        break;
                    }
                    case 3:
                    {
                        string text = $"{model.DirectDeps.Count} / {model.ReverseDeps.Count}";
                        GUI.Label(new Rect(rect.x + 4f, rect.y + 1f, rect.width - 8f, rect.height - 2f), text, rightAlignedMiniStyle);
                        break;
                    }
                    case 4:
                    {
                        string sizeText = VFSUtility.FormatBytes(model.Package.EstimatedSourceBytes);
                        GUI.Label(new Rect(rect.x + 4f, rect.y + 1f, rect.width - 10f, rect.height - 2f), sizeText, rightAlignedMiniStyle);
                        break;
                    }
                }
            }

            private static void EnsureStyles()
            {
                if (rightAlignedMiniStyle == null)
                {
                    rightAlignedMiniStyle = new GUIStyle(EditorStyles.miniLabel)
                    {
                        alignment = TextAnchor.MiddleRight
                    };
                }
                if (badgeStyle == null)
                {
                    badgeStyle = new GUIStyle(EditorStyles.miniBoldLabel)
                    {
                        alignment = TextAnchor.MiddleLeft
                    };
                }
            }
        }

        private readonly Action repaintCallback;

        private AnalysisSnapshot snapshot;
        private SearchField searchField;
        private TreeViewState tableTreeState;
        private MultiColumnHeader tableHeader;
        private PackageTableTreeView tableView;

        private string searchText = string.Empty;
        private FilterCategory categoryFilter = FilterCategory.All;
        private bool showStats = true;
        private bool showAlerts = true;

        private PackageRowModel selectedPackage;
        private DetailTab selectedDetailTab = DetailTab.Assets;
        private DetailAssetSortMode detailAssetSortMode = DetailAssetSortMode.SizeDesc;
        private DetailDepSortMode detailDepSortMode = DetailDepSortMode.SizeDesc;
        private AssetTypeGroup? assetTypeFilter;
        private DetailViewCache detailCache;
        private float detailPaneRatio = 0.38f;
        private bool isDraggingSplitter;
        private Vector2 alertsScroll;
        private Vector2 detailScroll;

        private static GUIStyle detailHeaderStyle;
        private static GUIStyle rightMiniStyle;
        private static GUIStyle centerSubtleMiniStyle;
        private static GUIStyle chipButtonStyle;
        private static GUIStyle chipActiveButtonStyle;

        public DateTime? LastAnalyzedAtLocal => snapshot?.AnalyzedAtLocal;

        public VFSAnalysisPanel(Action repaintCallback)
        {
            this.repaintCallback = repaintCallback;
        }

        private static readonly Dictionary<string, AssetTypeGroup> AssetExtTypeCache =
            new Dictionary<string, AssetTypeGroup>(StringComparer.OrdinalIgnoreCase);

        public void SetGroupingResult(VFSGroupingResult result)
        {
            AssetExtTypeCache.Clear();
            snapshot = result != null ? AnalysisSnapshot.Build(result) : null;
            detailCache = null;
            assetTypeFilter = null;
            if (snapshot != null)
                showAlerts = snapshot.Result.ExternalStrongRefIssues.Count > 0;

            EnsureTableInitialized();
            RefreshTableFilter(selectedPackage?.Package.PackageName);
            repaintCallback?.Invoke();
        }

        public void OnGUI()
        {
            EnsureTableInitialized();

            if (snapshot == null)
            {
                EditorGUILayout.Space(8f);
                EditorGUILayout.HelpBox(
                    "请在「构建与部署」页点击「试算分析」或执行一次构建，这里将展示：\n" +
                    "• 包分类统计与体积区间分布（点击分类行可联动筛选）\n" +
                    "• 首包强引用冲突告警（BuildSettings 场景 / Resources）\n" +
                    "• 可排序多列表格与包详情检视器（支持搜单资产归属、点击资产 Ping 定位、点击依赖/被依赖包一键跳转）",
                    MessageType.Info);
                return;
            }

            DrawToolbar();
            DrawKpiStrip();

            if (showStats)
                DrawStatsPanel();

            if (showAlerts && snapshot.Result.ExternalStrongRefIssues.Count > 0)
                DrawStrongRefAlertsPanel();

            DrawSplitTableAndDetail();
        }

        private void EnsureTableInitialized()
        {
            if (searchField == null)
                searchField = new SearchField();

            if (tableTreeState == null)
                tableTreeState = new TreeViewState();

            if (tableHeader == null)
            {
                var columns = new[]
                {
                    new MultiColumnHeaderState.Column
                    {
                        headerContent = new GUIContent("名称 / 包名"),
                        width = 300f,
                        minWidth = 180f,
                        autoResize = true,
                        allowToggleVisibility = false
                    },
                    new MultiColumnHeaderState.Column
                    {
                        headerContent = new GUIContent("分组类型"),
                        width = 96f,
                        minWidth = 76f,
                        maxWidth = 130f,
                        autoResize = false
                    },
                    new MultiColumnHeaderState.Column
                    {
                        headerContent = new GUIContent("资产(+内联)"),
                        headerTextAlignment = TextAlignment.Right,
                        width = 96f,
                        minWidth = 76f,
                        maxWidth = 130f,
                        autoResize = false
                    },
                    new MultiColumnHeaderState.Column
                    {
                        headerContent = new GUIContent("依赖/被依赖"),
                        headerTextAlignment = TextAlignment.Right,
                        width = 86f,
                        minWidth = 72f,
                        maxWidth = 110f,
                        autoResize = false
                    },
                    new MultiColumnHeaderState.Column
                    {
                        headerContent = new GUIContent("预估体积"),
                        headerTextAlignment = TextAlignment.Right,
                        width = 96f,
                        minWidth = 78f,
                        maxWidth = 130f,
                        autoResize = false
                    }
                };

                var headerState = new MultiColumnHeaderState(columns);
                tableHeader = new MultiColumnHeader(headerState);
                tableHeader.SetSorting(4, false);
                tableHeader.ResizeToFit();
            }

            if (tableView == null)
            {
                tableView = new PackageTableTreeView(
                    tableTreeState,
                    tableHeader,
                    pkg =>
                    {
                        if (!ReferenceEquals(selectedPackage, pkg))
                        {
                            selectedPackage = pkg;
                            assetTypeFilter = null;
                            detailCache = null;
                            detailScroll = Vector2.zero;
                        }
                        repaintCallback?.Invoke();
                    });
            }
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            if (snapshot != null)
            {
                int nextFilter = EditorGUILayout.Popup(
                    (int)categoryFilter,
                    snapshot.CategoryDropdownLabels,
                    EditorStyles.toolbarPopup,
                    GUILayout.Width(165f));
                if (nextFilter != (int)categoryFilter)
                {
                    categoryFilter = (FilterCategory)nextFilter;
                    RefreshTableFilter(selectedPackage?.Package.PackageName);
                }

                GUILayout.Space(4f);
                Rect searchRect = GUILayoutUtility.GetRect(140f, 18f, GUILayout.ExpandWidth(true));
                searchRect.y += 2f;
                string nextSearch = searchField.OnGUI(searchRect, searchText);
                if (!string.Equals(nextSearch, searchText, StringComparison.Ordinal))
                {
                    searchText = nextSearch;
                    RefreshTableFilter(selectedPackage?.Package.PackageName);
                }

                GUILayout.Space(4f);
                showStats = GUILayout.Toggle(showStats, "统计", EditorStyles.toolbarButton, GUILayout.Width(44f));

                int alertCount = snapshot.Result.ExternalStrongRefIssues.Count;
                Color prevColor = GUI.color;
                if (alertCount > 0)
                    GUI.color = new Color(1f, 0.45f, 0.45f);
                showAlerts = GUILayout.Toggle(showAlerts, $"告警({alertCount})", EditorStyles.toolbarButton, GUILayout.Width(64f));
                GUI.color = prevColor;
            }
            else
            {
                GUILayout.FlexibleSpace();
            }

            EditorGUILayout.EndHorizontal();
        }

        private void DrawKpiStrip()
        {
            VFSGroupingResult res = snapshot.Result;
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);

            DrawKpiItem("总包数", snapshot.TotalPackageCount.ToString());
            DrawKpiSeparator();
            DrawKpiItem("预估总体积", VFSUtility.FormatBytes(snapshot.TotalSourceBytes));
            DrawKpiSeparator();
            DrawKpiItem("显式条目", res.ExplicitAssets.Count.ToString());
            DrawKpiSeparator();
            DrawKpiItem("共享包", $"{snapshot.SharedCount} (叶子桶 {res.TinyLeafBucketedAssetCount} 资产)");
            if (res.SceneExclusiveSplitPackageCount > 0)
            {
                DrawKpiSeparator();
                DrawKpiItem("场景拆包", $"{res.SceneExclusiveSplitPackageCount} ({res.SceneExclusiveSplitAssetCount} 资产)");
            }
            DrawKpiSeparator();
            DrawKpiItem("合环 / 破环", $"{res.MergedAssetCycleCount} / {res.BrokenCycleCount}");

            GUILayout.FlexibleSpace();

            int issues = res.ExternalStrongRefIssues.Count;
            Color prev = GUI.color;
            GUI.color = issues > 0 ? new Color(1f, 0.42f, 0.42f) : new Color(0.55f, 0.90f, 0.55f);
            string alertText = issues > 0 ? $"⚠ 强引用告警: {issues}" : "✓ 零强引用冲突";
            if (GUILayout.Button(alertText, EditorStyles.miniBoldLabel))
            {
                if (issues > 0)
                    showAlerts = !showAlerts;
            }
            GUI.color = prev;

            EditorGUILayout.EndHorizontal();
        }

        private static void DrawKpiItem(string label, string value)
        {
            EditorGUILayout.LabelField($"{label}:", EditorStyles.miniLabel, GUILayout.Width(CalcLabelWidth(label + ":")));
            EditorGUILayout.LabelField(value, EditorStyles.miniBoldLabel, GUILayout.Width(CalcBoldLabelWidth(value) + 4f));
        }

        private static void DrawKpiSeparator()
        {
            Color prev = GUI.color;
            GUI.color = new Color(0.5f, 0.5f, 0.5f, 0.55f);
            EditorGUILayout.LabelField("|", EditorStyles.miniLabel, GUILayout.Width(10f));
            GUI.color = prev;
        }

        private void DrawStatsPanel()
        {
            int visibleCatRows = CountVisibleCategoryRows();
            SizeBand[] bands = snapshot.SizeBands;
            int totalCount = snapshot.TotalPackageCount;

            float leftContentH = 20f + visibleCatRows * 19f;
            float rightContentH = 22f + bands.Length * 18f;
            float cardHeight = Mathf.Max(leftContentH, rightContentH) + 10f;

            EditorGUILayout.BeginHorizontal(GUILayout.ExpandWidth(true));

            // 左框：包分类构成（自适应填充左侧宽度）
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.ExpandWidth(true), GUILayout.Height(cardHeight));
            EditorGUILayout.LabelField("包分类构成（点击分类行筛选表格）", EditorStyles.miniBoldLabel);
            DrawClickableStatRow("Explicit / Merge", FilterCategory.ExplicitOrMerge);
            DrawClickableStatRow("Scene", FilterCategory.Scene);
            DrawClickableStatRow("SceneExcl (场景独占拆包)", FilterCategory.SceneExclusive);
            DrawClickableStatRow("RawFile", FilterCategory.RawFile);
            DrawClickableStatRow("SharedLarge (≥2MB)", FilterCategory.SharedLarge);
            DrawClickableStatRow("SharedDir (物理目录)", FilterCategory.SharedDir);
            DrawClickableStatRow("TinyLeafBucket (8桶)", FilterCategory.TinyLeafBucket);
            DrawClickableStatRow("常驻 / 环路", FilterCategory.ResidentOrCycle);
            EditorGUILayout.EndVertical();

            // 右框：包体积分布（4 色堆叠柱状图 + 右上角色块图例，固定靠右）
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Width(372f), GUILayout.Height(cardHeight));
            DrawSizeBandHeaderWithLegend();

            for (int i = 0; i < bands.Length; i++)
                DrawSizeBandBar(bands[i], totalCount);

            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();
        }

        private static void DrawSizeBandHeaderWithLegend()
        {
            Rect headerRect = EditorGUILayout.GetControlRect(false, 18f);
            EditorGUI.LabelField(new Rect(headerRect.x, headerRect.y, 90f, headerRect.height), "包体积分布", EditorStyles.miniBoldLabel);

            string[] labels = { "显式", "共享", "场景", "Raw" };
            float cursorX = headerRect.xMax - 2f;
            for (int s = labels.Length - 1; s >= 0; s--)
            {
                float textW = EditorStyles.miniLabel.CalcSize(new GUIContent(labels[s])).x + 2f;
                const float swatchSize = 8f;
                const float gapSwatch = 3f;
                const float gapItem = 8f;

                var textRect = new Rect(cursorX - textW, headerRect.y, textW, headerRect.height);
                var swatchRect = new Rect(
                    textRect.x - gapSwatch - swatchSize,
                    headerRect.y + (headerRect.height - swatchSize) * 0.5f,
                    swatchSize,
                    swatchSize);

                EditorGUI.DrawRect(swatchRect, GetBandSegmentColor(s));
                EditorGUI.LabelField(textRect, labels[s], EditorStyles.miniLabel);
                cursorX = swatchRect.x - gapItem;
            }
        }

        private int CountVisibleCategoryRows()
        {
            int count = 0;
            FilterCategory[] cats =
            {
                FilterCategory.ExplicitOrMerge,
                FilterCategory.Scene,
                FilterCategory.SceneExclusive,
                FilterCategory.RawFile,
                FilterCategory.SharedLarge,
                FilterCategory.SharedDir,
                FilterCategory.TinyLeafBucket,
                FilterCategory.ResidentOrCycle
            };
            for (int i = 0; i < cats.Length; i++)
            {
                if (snapshot.CategoryCounts[(int)cats[i]] > 0)
                    count++;
            }
            return count;
        }

        private void DrawClickableStatRow(string label, FilterCategory cat)
        {
            int idx = (int)cat;
            int count = snapshot.CategoryCounts[idx];
            if (count == 0)
                return;

            ulong bytes = snapshot.CategoryBytes[idx];
            float pct = snapshot.TotalPackageCount > 0 ? (count * 100f / snapshot.TotalPackageCount) : 0f;
            bool active = categoryFilter == cat;

            Rect row = EditorGUILayout.GetControlRect(false, 17f);
            if (active)
            {
                Color hl = EditorGUIUtility.isProSkin
                    ? new Color(0.22f, 0.42f, 0.68f, 0.45f)
                    : new Color(0.24f, 0.52f, 0.85f, 0.28f);
                EditorGUI.DrawRect(row, hl);
            }

            if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && row.Contains(Event.current.mousePosition))
            {
                categoryFilter = active ? FilterCategory.All : cat;
                RefreshTableFilter(selectedPackage?.Package.PackageName);
                Event.current.Use();
            }

            const float sizeW = 64f;
            const float countW = 86f;
            const float padX = 4f;

            var sizeRect = new Rect(row.xMax - sizeW - padX, row.y, sizeW, row.height);
            var countRect = new Rect(sizeRect.x - countW - 4f, row.y, countW, row.height);
            var labelRect = new Rect(row.x + padX, row.y, Mathf.Max(80f, countRect.x - row.x - padX - 4f), row.height);

            EditorGUI.LabelField(labelRect, label, active ? EditorStyles.miniBoldLabel : EditorStyles.miniLabel);
            EditorGUI.LabelField(countRect, $"{count} 包 ({pct:F1}%)", GetRightMiniStyle());
            EditorGUI.LabelField(sizeRect, VFSUtility.FormatBytes(bytes), GetRightMiniStyle());
        }

        private static void DrawSizeBandBar(SizeBand band, int totalCount)
        {
            float ratio = totalCount > 0 ? (float)band.Count / totalCount : 0f;
            Rect row = EditorGUILayout.GetControlRect(false, 16f);

            var labelRect = new Rect(row.x, row.y, 86f, row.height);
            var barBgRect = new Rect(labelRect.xMax + 4f, row.y + 3f, Mathf.Max(30f, row.width - 234f), row.height - 6f);
            var textRect = new Rect(barBgRect.xMax + 6f, row.y, 136f, row.height);

            EditorGUI.LabelField(labelRect, band.Label, EditorStyles.miniLabel);

            Color trackColor = EditorGUIUtility.isProSkin ? new Color(0.14f, 0.14f, 0.14f, 1f) : new Color(0.76f, 0.76f, 0.76f, 1f);
            EditorGUI.DrawRect(barBgRect, trackColor);
            if (band.Count > 0 && ratio > 0f && band.SegmentCounts != null)
            {
                float totalFillW = Mathf.Min(barBgRect.width, Mathf.Max(3f, barBgRect.width * ratio));
                int lastActiveSeg = -1;
                for (int s = 0; s < band.SegmentCounts.Length; s++)
                {
                    if (band.SegmentCounts[s] > 0)
                        lastActiveSeg = s;
                }

                // 按整数像素对齐累计边界，避免浮点数 DrawRect 光栅化舍入产生 1px 黑缝
                float barStartX = Mathf.Round(barBgRect.x);
                float barEndX = Mathf.Round(barBgRect.x + totalFillW);
                float fillSpan = Mathf.Max(1f, barEndX - barStartX);
                float prevX = barStartX;
                int cumulativeCount = 0;

                for (int s = 0; s < band.SegmentCounts.Length; s++)
                {
                    int segCount = band.SegmentCounts[s];
                    if (segCount <= 0)
                        continue;

                    cumulativeCount += segCount;
                    float nextX = s == lastActiveSeg
                        ? barEndX
                        : Mathf.Min(barEndX, Mathf.Max(prevX + 2f, Mathf.Round(barStartX + fillSpan * ((float)cumulativeCount / band.Count))));

                    if (nextX > prevX)
                    {
                        EditorGUI.DrawRect(new Rect(prevX, barBgRect.y, nextX - prevX, barBgRect.height), GetBandSegmentColor(s));
                        prevX = nextX;
                    }
                }
            }

            EditorGUI.LabelField(textRect, $"{band.Count}包 ({ratio * 100f:F0}%) {VFSUtility.FormatBytes(band.Bytes)}", GetRightMiniStyle());
            if (!string.IsNullOrEmpty(band.Tooltip))
                GUI.Label(row, new GUIContent(string.Empty, band.Tooltip));
        }

        private static Color GetBandSegmentColor(int segmentIndex)
        {
            bool dark = EditorGUIUtility.isProSkin;
            switch (segmentIndex)
            {
                case 0: return dark ? new Color(0.36f, 0.78f, 0.48f, 1f) : new Color(0.16f, 0.58f, 0.28f, 1f); // 显式
                case 1: return dark ? new Color(0.94f, 0.56f, 0.28f, 1f) : new Color(0.82f, 0.40f, 0.12f, 1f); // 共享/系统
                case 2: return dark ? new Color(0.36f, 0.72f, 0.96f, 1f) : new Color(0.12f, 0.48f, 0.78f, 1f); // 场景
                default: return dark ? new Color(0.92f, 0.74f, 0.26f, 1f) : new Color(0.74f, 0.52f, 0.06f, 1f); // Raw
            }
        }

        private void DrawStrongRefAlertsPanel()
        {
            List<VFSExternalStrongRefIssue> issues = snapshot.Result.ExternalStrongRefIssues;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            Color prev = GUI.color;
            GUI.color = new Color(1f, 0.50f, 0.45f);
            EditorGUILayout.LabelField(
                $"⚠ 发现 {issues.Count} 处首包强引用冲突（BuildSettings 启用场景 / Resources 强引用了 VFS 打包资产）",
                EditorStyles.miniBoldLabel);
            GUI.color = prev;

            float listHeight = Mathf.Min(issues.Count * 20f + 4f, 110f);
            alertsScroll = EditorGUILayout.BeginScrollView(alertsScroll, GUILayout.Height(listHeight));
            for (int i = 0; i < issues.Count; i++)
            {
                VFSExternalStrongRefIssue issue = issues[i];
                EditorGUILayout.BeginHorizontal();
                string tag = issue.IsExplicitVfsAsset ? "显式VFS" : "VFS依赖";
                EditorGUILayout.LabelField(
                    $"[{issue.SourceKind}] {issue.SourceUnityPath}  →  [{tag}] {issue.ReferencedVfsUnityPath}",
                    EditorStyles.miniLabel);
                if (GUILayout.Button("定位引用方", EditorStyles.miniButton, GUILayout.Width(72f)))
                    PingAsset(issue.SourceUnityPath);
                if (GUILayout.Button("定位VFS", EditorStyles.miniButton, GUILayout.Width(60f)))
                    PingAsset(issue.ReferencedVfsUnityPath);
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private void DrawSplitTableAndDetail()
        {
            Rect area = GUILayoutUtility.GetRect(10f, 100000f, 180f, 100000f, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            if (area.height < 60f || area.width < 60f)
                return;

            const float splitterHeight = 6f;
            const float footerHeight = 19f;
            float minTableH = 84f;
            float minDetailH = 96f;

            float detailHeight = Mathf.Clamp(area.height * detailPaneRatio, minDetailH, Mathf.Max(minDetailH, area.height - minTableH - splitterHeight - footerHeight));
            float tableTotalHeight = Mathf.Max(minTableH, area.height - detailHeight - splitterHeight);

            var tableRect = new Rect(area.x, area.y, area.width, Mathf.Max(40f, tableTotalHeight - footerHeight));
            var footerRect = new Rect(area.x, tableRect.yMax, area.width, footerHeight);
            var splitterRect = new Rect(area.x, footerRect.yMax, area.width, splitterHeight);
            var detailRect = new Rect(area.x, splitterRect.yMax, area.width, Mathf.Max(40f, area.yMax - splitterRect.yMax));

            // 1. 主多列表格
            tableView.OnGUI(tableRect);

            // 2. 表格底部筛选统计条
            DrawTableFooter(footerRect);

            // 3. 可拖动水平分隔条
            HandleSplitter(splitterRect, area);

            // 4. 底部选中包详情面板
            DrawDetailPane(detailRect);
        }

        private void DrawTableFooter(Rect rect)
        {
            Color bg = EditorGUIUtility.isProSkin ? new Color(0.18f, 0.18f, 0.18f, 1f) : new Color(0.84f, 0.84f, 0.84f, 1f);
            Color border = EditorGUIUtility.isProSkin ? new Color(0.11f, 0.11f, 0.11f, 1f) : new Color(0.65f, 0.65f, 0.65f, 1f);
            EditorGUI.DrawRect(rect, bg);
            EditorGUI.DrawRect(new Rect(rect.x, rect.yMax - 1f, rect.width, 1f), border);

            bool hasFilter = categoryFilter != FilterCategory.All || !string.IsNullOrEmpty(searchText);
            string summary = $"显示 {tableView.VisibleCount} / {snapshot.TotalPackageCount} 个包  ·  当前筛选合计: {VFSUtility.FormatBytes(tableView.FilteredTotalBytes)}";
            EditorGUI.LabelField(new Rect(rect.x + 6f, rect.y + 1f, rect.width - (hasFilter ? 82f : 12f), rect.height - 2f), summary, EditorStyles.miniLabel);

            if (hasFilter)
            {
                if (GUI.Button(new Rect(rect.xMax - 72f, rect.y + 1f, 68f, rect.height - 2f), "重置筛选", EditorStyles.miniButton))
                {
                    categoryFilter = FilterCategory.All;
                    searchText = string.Empty;
                    RefreshTableFilter(selectedPackage?.Package.PackageName);
                }
            }
        }

        private void HandleSplitter(Rect splitterRect, Rect totalArea)
        {
            EditorGUIUtility.AddCursorRect(splitterRect, MouseCursor.ResizeVertical);

            Color lineColor = EditorGUIUtility.isProSkin ? new Color(0.10f, 0.10f, 0.10f, 1f) : new Color(0.58f, 0.58f, 0.58f, 1f);
            Color gripColor = EditorGUIUtility.isProSkin ? new Color(0.36f, 0.36f, 0.36f, 1f) : new Color(0.72f, 0.72f, 0.72f, 1f);
            EditorGUI.DrawRect(splitterRect, lineColor);
            EditorGUI.DrawRect(new Rect(splitterRect.x + splitterRect.width * 0.5f - 22f, splitterRect.y + 2f, 44f, 2f), gripColor);

            Event evt = Event.current;
            if (evt == null)
                return;

            if (evt.type == EventType.MouseDown && evt.button == 0 && splitterRect.Contains(evt.mousePosition))
            {
                if (evt.clickCount == 2)
                {
                    detailPaneRatio = 0.38f;
                    repaintCallback?.Invoke();
                }
                else
                {
                    isDraggingSplitter = true;
                }
                evt.Use();
            }
            else if (evt.type == EventType.MouseDrag && isDraggingSplitter)
            {
                float newDetailH = totalArea.yMax - evt.mousePosition.y;
                detailPaneRatio = Mathf.Clamp(newDetailH / Mathf.Max(1f, totalArea.height), 0.20f, 0.70f);
                repaintCallback?.Invoke();
                evt.Use();
            }
            else if ((evt.type == EventType.MouseUp || evt.rawType == EventType.MouseUp) && isDraggingSplitter)
            {
                isDraggingSplitter = false;
                repaintCallback?.Invoke();
            }
        }

        private void DrawDetailPane(Rect rect)
        {
            Color bg = EditorGUIUtility.isProSkin ? new Color(0.20f, 0.20f, 0.20f, 1f) : new Color(0.90f, 0.90f, 0.90f, 1f);
            EditorGUI.DrawRect(rect, bg);

            if (selectedPackage == null)
            {
                GUI.Label(new Rect(rect.x + 12f, rect.y + 12f, rect.width - 24f, 20f), "在上方表格中选中任意包，查看其包含资产、内联独占依赖以及上下游依赖链。", EditorStyles.centeredGreyMiniLabel);
                return;
            }

            PlannedPackage pkg = selectedPackage.Package;
            const float headerH = 24f;
            const float tabBarH = 20f;

            // 1. 包头信息条
            var headerRect = new Rect(rect.x, rect.y, rect.width, headerH);
            Color hdrBg = EditorGUIUtility.isProSkin ? new Color(0.16f, 0.16f, 0.16f, 1f) : new Color(0.83f, 0.83f, 0.83f, 1f);
            EditorGUI.DrawRect(headerRect, hdrBg);

            float hx = headerRect.x + 6f;
            if (selectedPackage.Icon != null)
            {
                GUI.DrawTexture(new Rect(hx, headerRect.y + 4f, 16f, 16f), selectedPackage.Icon, ScaleMode.ScaleToFit);
                hx += 20f;
            }

            const float copyBtnW = 64f;
            const float rightMetaW = 240f;
            float titleW = Mathf.Max(80f, headerRect.width - (hx - headerRect.x) - copyBtnW - rightMetaW - 14f);
            GUI.Label(new Rect(hx, headerRect.y + 3f, titleW, 18f), $"{selectedPackage.DisplayTitle}  [{pkg.PackageName}]", GetDetailHeaderStyle());

            var copyBtnRect = new Rect(hx + titleW + 4f, headerRect.y + 3f, copyBtnW, 18f);
            if (GUI.Button(copyBtnRect, "复制包名", EditorStyles.miniButton))
            {
                EditorGUIUtility.systemCopyBuffer = pkg.PackageName;
            }

            string metaText = $"{pkg.GroupingTag}  ·  {VFSUtility.FormatBytes(pkg.EstimatedSourceBytes)}";
            GUI.Label(new Rect(headerRect.xMax - rightMetaW - 6f, headerRect.y + 3f, rightMetaW, 18f), metaText, GetRightMiniStyle());

            // 2. 详情三子页签 + 右侧排序选择器
            var tabRect = new Rect(rect.x, headerRect.yMax, rect.width, tabBarH);
            GUI.Box(tabRect, GUIContent.none, EditorStyles.toolbar);

            string assetsTabLabel = pkg.InlinedImplicitAssets.Count > 0
                ? $"包含资产 ({pkg.Assets.Count} +{pkg.InlinedImplicitAssets.Count}内联)"
                : $"包含资产 ({pkg.Assets.Count})";
            string[] tabLabels =
            {
                assetsTabLabel,
                $"直接依赖 ({selectedPackage.DirectDeps.Count})",
                $"被谁依赖 ({selectedPackage.ReverseDeps.Count})"
            };

            const float sortPopupW = 132f;
            float maxTabW = Mathf.Max(140f, tabRect.width - sortPopupW - 14f);
            var tabButtonsRect = new Rect(tabRect.x + 4f, tabRect.y, Mathf.Min(420f, maxTabW), tabBarH);
            int nextTab = GUI.Toolbar(tabButtonsRect, (int)selectedDetailTab, tabLabels, EditorStyles.toolbarButton);
            if (nextTab != (int)selectedDetailTab)
            {
                selectedDetailTab = (DetailTab)nextTab;
                detailScroll = Vector2.zero;
            }

            var sortPopupRect = new Rect(tabRect.xMax - sortPopupW - 4f, tabRect.y, sortPopupW, tabBarH);
            if (selectedDetailTab == DetailTab.Assets)
            {
                int nextSort = EditorGUI.Popup(sortPopupRect, (int)detailAssetSortMode, AssetSortLabels, EditorStyles.toolbarPopup);
                if (nextSort != (int)detailAssetSortMode)
                {
                    detailAssetSortMode = (DetailAssetSortMode)nextSort;
                    detailCache = null;
                    detailScroll = Vector2.zero;
                }
            }
            else
            {
                int nextSort = EditorGUI.Popup(sortPopupRect, (int)detailDepSortMode, DepSortLabels, EditorStyles.toolbarPopup);
                if (nextSort != (int)detailDepSortMode)
                {
                    detailDepSortMode = (DetailDepSortMode)nextSort;
                    detailCache = null;
                    detailScroll = Vector2.zero;
                }
            }

            DetailViewCache cache = GetOrBuildDetailCache(selectedPackage);
            float bodyTopY = tabRect.yMax;

            // 2b. 包含资产页签：当资产总数 >= 2 时展示按体积降序排列的类型构成筛选条
            if (selectedDetailTab == DetailTab.Assets &&
                selectedPackage.TotalAssetCount >= 2 &&
                cache.TypeSummaries.Count > 0)
            {
                const float typeBarH = 22f;
                var typeBarRect = new Rect(rect.x, bodyTopY, rect.width, typeBarH);
                DrawDetailTypeSummaryBar(typeBarRect, cache);
                bodyTopY = typeBarRect.yMax;
            }

            // 3. 明细滚动区
            var bodyRect = new Rect(rect.x, bodyTopY, rect.width, Mathf.Max(20f, rect.yMax - bodyTopY));
            switch (selectedDetailTab)
            {
                case DetailTab.Assets:
                    DrawDetailAssetsList(bodyRect, cache);
                    break;
                case DetailTab.DirectDeps:
                    DrawDetailPackageLinksList(bodyRect, cache.SortedDirectDeps, "该包无直接下游依赖包。");
                    break;
                case DetailTab.ReverseDeps:
                    DrawDetailPackageLinksList(bodyRect, cache.SortedReverseDeps, "无上游包依赖此包（通常为显式入口包 / 场景包 / RawFile）。");
                    break;
            }
        }

        private DetailViewCache GetOrBuildDetailCache(PackageRowModel row)
        {
            if (detailCache != null &&
                ReferenceEquals(detailCache.Package, row) &&
                detailCache.AssetSortMode == detailAssetSortMode &&
                detailCache.AssetTypeFilter == assetTypeFilter &&
                detailCache.DepSortMode == detailDepSortMode)
            {
                return detailCache;
            }

            var cache = new DetailViewCache
            {
                Package = row,
                AssetSortMode = detailAssetSortMode,
                AssetTypeFilter = assetTypeFilter,
                DepSortMode = detailDepSortMode
            };

            PlannedPackage pkg = row.Package;
            ulong totalPackageBytes = pkg.EstimatedSourceBytes;
            var summaryMap = new Dictionary<AssetTypeGroup, AssetTypeSummary>();

            void AccumulateSummary(VFSBuildAssetNode asset, bool isInlined)
            {
                AssetTypeGroup group = ClassifyAssetTypeGroup(asset);
                if (!summaryMap.TryGetValue(group, out AssetTypeSummary sum))
                {
                    sum = new AssetTypeSummary
                    {
                        Group = group,
                        Label = GetAssetTypeLabel(group)
                    };
                    summaryMap.Add(group, sum);
                }

                if (isInlined)
                {
                    sum.InlinedCount++;
                    sum.InlinedBytes += asset.FileSizeBytes;
                }
                else
                {
                    sum.PrimaryCount++;
                    sum.PrimaryBytes += asset.FileSizeBytes;
                }
            }

            for (int i = 0; i < pkg.Assets.Count; i++)
                AccumulateSummary(pkg.Assets[i], isInlined: false);
            for (int i = 0; i < pkg.InlinedImplicitAssets.Count; i++)
                AccumulateSummary(pkg.InlinedImplicitAssets[i], isInlined: true);

            cache.TypeSummaries.AddRange(summaryMap.Values);
            cache.TypeSummaries.Sort((a, b) =>
            {
                int cmp = b.TotalBytes.CompareTo(a.TotalBytes);
                if (cmp != 0)
                    return cmp;
                cmp = b.TotalCount.CompareTo(a.TotalCount);
                return cmp != 0 ? cmp : a.Group.CompareTo(b.Group);
            });

            for (int i = 0; i < cache.TypeSummaries.Count; i++)
            {
                AssetTypeSummary s = cache.TypeSummaries[i];
                cache.TypeRankByVolume[s.Group] = i;
                s.Percent = totalPackageBytes > 0 ? (float)((double)s.TotalBytes * 100.0 / totalPackageBytes) : 0f;
                string pctStr = s.TotalBytes == 0
                    ? "0%"
                    : s.Percent < 1f
                        ? "<1%"
                        : s.Percent < 10f
                            ? $"{s.Percent:F1}%"
                            : $"{s.Percent:F0}%";
                s.ChipText = $"{s.Label} {s.TotalCount} · {VFSUtility.FormatBytes(s.TotalBytes)} ({pctStr})";
                s.Tooltip =
                    $"{s.Label}：共 {s.TotalCount} 个资产（主 {s.PrimaryCount} + 内联 {s.InlinedCount}）\n" +
                    $"预估体积：{VFSUtility.FormatBytes(s.TotalBytes)}（占本包 {s.Percent:F1}%；主 {VFSUtility.FormatBytes(s.PrimaryBytes)} / 内联 {VFSUtility.FormatBytes(s.InlinedBytes)}）\n" +
                    "点击仅查看该类型资产，再次点击取消筛选。";
            }

            for (int i = 0; i < pkg.Assets.Count; i++)
            {
                VFSBuildAssetNode asset = pkg.Assets[i];
                if (!assetTypeFilter.HasValue || ClassifyAssetTypeGroup(asset) == assetTypeFilter.Value)
                {
                    cache.FilteredPrimaryAssets.Add(asset);
                    cache.FilteredPrimaryBytes += asset.FileSizeBytes;
                }
            }

            for (int i = 0; i < pkg.InlinedImplicitAssets.Count; i++)
            {
                VFSBuildAssetNode asset = pkg.InlinedImplicitAssets[i];
                if (!assetTypeFilter.HasValue || ClassifyAssetTypeGroup(asset) == assetTypeFilter.Value)
                {
                    cache.FilteredInlinedAssets.Add(asset);
                    cache.FilteredInlinedBytes += asset.FileSizeBytes;
                }
            }

            Comparison<VFSBuildAssetNode> assetComparer = CreateAssetComparer(detailAssetSortMode, cache.TypeRankByVolume);
            cache.FilteredPrimaryAssets.Sort(assetComparer);
            cache.FilteredInlinedAssets.Sort(assetComparer);

            cache.SortedDirectDeps.AddRange(row.DirectDeps);
            cache.SortedReverseDeps.AddRange(row.ReverseDeps);
            Comparison<string> depComparer = CreateDepComparer(detailDepSortMode, snapshot.RowByName);
            cache.SortedDirectDeps.Sort(depComparer);
            cache.SortedReverseDeps.Sort(depComparer);

            detailCache = cache;
            return cache;
        }

        private static Comparison<VFSBuildAssetNode> CreateAssetComparer(
            DetailAssetSortMode mode,
            Dictionary<AssetTypeGroup, int> typeRankByVolume)
        {
            return (a, b) =>
            {
                int cmp;
                switch (mode)
                {
                    case DetailAssetSortMode.SizeDesc:
                        cmp = b.FileSizeBytes.CompareTo(a.FileSizeBytes);
                        break;
                    case DetailAssetSortMode.SizeAsc:
                        cmp = a.FileSizeBytes.CompareTo(b.FileSizeBytes);
                        break;
                    case DetailAssetSortMode.TypeThenSizeDesc:
                    {
                        AssetTypeGroup ga = ClassifyAssetTypeGroup(a);
                        AssetTypeGroup gb = ClassifyAssetTypeGroup(b);
                        int ra = typeRankByVolume.TryGetValue(ga, out int r1) ? r1 : int.MaxValue;
                        int rb = typeRankByVolume.TryGetValue(gb, out int r2) ? r2 : int.MaxValue;
                        cmp = ra.CompareTo(rb);
                        if (cmp == 0)
                            cmp = b.FileSizeBytes.CompareTo(a.FileSizeBytes);
                        break;
                    }
                    default:
                        cmp = string.Compare(a.UnityAssetPath, b.UnityAssetPath, StringComparison.OrdinalIgnoreCase);
                        break;
                }

                if (cmp == 0)
                    cmp = string.Compare(a.UnityAssetPath, b.UnityAssetPath, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
            };
        }

        private static Comparison<string> CreateDepComparer(
            DetailDepSortMode mode,
            Dictionary<string, PackageRowModel> rowByName)
        {
            return (a, b) =>
            {
                rowByName.TryGetValue(a, out PackageRowModel ma);
                rowByName.TryGetValue(b, out PackageRowModel mb);
                ulong sizeA = ma != null ? ma.Package.EstimatedSourceBytes : 0UL;
                ulong sizeB = mb != null ? mb.Package.EstimatedSourceBytes : 0UL;

                int cmp;
                switch (mode)
                {
                    case DetailDepSortMode.SizeDesc:
                        cmp = sizeB.CompareTo(sizeA);
                        break;
                    case DetailDepSortMode.SizeAsc:
                        cmp = sizeA.CompareTo(sizeB);
                        break;
                    case DetailDepSortMode.NameAsc:
                    {
                        string titleA = ma != null ? ma.DisplayTitle : a;
                        string titleB = mb != null ? mb.DisplayTitle : b;
                        cmp = string.Compare(titleA, titleB, StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                    case DetailDepSortMode.CategoryThenSizeDesc:
                    {
                        string catA = ma != null ? ma.CategoryShortLabel : string.Empty;
                        string catB = mb != null ? mb.CategoryShortLabel : string.Empty;
                        cmp = string.Compare(catA, catB, StringComparison.OrdinalIgnoreCase);
                        if (cmp == 0)
                            cmp = sizeB.CompareTo(sizeA);
                        break;
                    }
                    default:
                        cmp = sizeB.CompareTo(sizeA);
                        break;
                }

                return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            };
        }

        private void DrawDetailTypeSummaryBar(Rect barRect, DetailViewCache cache)
        {
            EnsureDetailStyles();

            Color bg = EditorGUIUtility.isProSkin ? new Color(0.17f, 0.17f, 0.17f, 1f) : new Color(0.86f, 0.86f, 0.86f, 1f);
            Color border = EditorGUIUtility.isProSkin ? new Color(0.11f, 0.11f, 0.11f, 1f) : new Color(0.68f, 0.68f, 0.68f, 1f);
            EditorGUI.DrawRect(barRect, bg);
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.yMax - 1f, barRect.width, 1f), border);

            float x = barRect.x + 6f;
            float chipY = barRect.y + 2f;
            float chipH = barRect.height - 4f;
            const float gap = 4f;
            const float overflowBtnW = 48f;

            // 若当前已按某类型筛选，左侧提供快捷「全部」复位按钮
            if (assetTypeFilter.HasValue)
            {
                const float allBtnW = 38f;
                if (GUI.Button(new Rect(x, chipY, allBtnW, chipH), new GUIContent("全部", "清除类型筛选，显示本包全部资产"), chipButtonStyle))
                {
                    assetTypeFilter = null;
                    detailCache = null;
                    detailScroll = Vector2.zero;
                    return;
                }
                x += allBtnW + gap;
            }

            List<AssetTypeSummary> summaries = cache.TypeSummaries;
            int overflowStartIndex = summaries.Count;

            for (int i = 0; i < summaries.Count; i++)
            {
                AssetTypeSummary s = summaries[i];
                bool isActive = assetTypeFilter.HasValue && assetTypeFilter.Value == s.Group;
                GUIStyle style = isActive ? chipActiveButtonStyle : chipButtonStyle;
                var content = new GUIContent(s.ChipText, s.Tooltip);
                float w = Mathf.Ceil(style.CalcSize(content).x) + 10f;

                bool hasMoreAfter = i < summaries.Count - 1;
                float reserveRight = hasMoreAfter ? (overflowBtnW + gap + 4f) : 6f;
                if (x + w > barRect.xMax - reserveRight && i > 0)
                {
                    overflowStartIndex = i;
                    break;
                }

                float drawW = Mathf.Min(w, Mathf.Max(40f, barRect.xMax - x - 6f));
                Color prevBg = GUI.backgroundColor;
                if (isActive)
                    GUI.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.32f, 0.62f, 0.96f, 1f) : new Color(0.45f, 0.72f, 1f, 1f);

                if (GUI.Button(new Rect(x, chipY, drawW, chipH), content, style))
                {
                    assetTypeFilter = isActive ? (AssetTypeGroup?)null : s.Group;
                    detailCache = null;
                    detailScroll = Vector2.zero;
                    GUI.backgroundColor = prevBg;
                    return;
                }

                GUI.backgroundColor = prevBg;
                x += drawW + gap;
            }

            if (overflowStartIndex < summaries.Count)
            {
                int hiddenCount = summaries.Count - overflowStartIndex;
                bool activeInOverflow = false;
                for (int i = overflowStartIndex; i < summaries.Count; i++)
                {
                    if (assetTypeFilter.HasValue && assetTypeFilter.Value == summaries[i].Group)
                    {
                        activeInOverflow = true;
                        break;
                    }
                }

                Color prevBg = GUI.backgroundColor;
                if (activeInOverflow)
                    GUI.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.32f, 0.62f, 0.96f, 1f) : new Color(0.45f, 0.72f, 1f, 1f);

                var overflowRect = new Rect(barRect.xMax - overflowBtnW - 4f, chipY, overflowBtnW, chipH);
                if (GUI.Button(overflowRect, new GUIContent($"+{hiddenCount} ▾", "展开其余资产类型"), activeInOverflow ? chipActiveButtonStyle : chipButtonStyle))
                {
                    var menu = new GenericMenu();
                    for (int i = overflowStartIndex; i < summaries.Count; i++)
                    {
                        AssetTypeSummary item = summaries[i];
                        bool on = assetTypeFilter.HasValue && assetTypeFilter.Value == item.Group;
                        menu.AddItem(new GUIContent(item.ChipText), on, () =>
                        {
                            assetTypeFilter = on ? (AssetTypeGroup?)null : item.Group;
                            detailCache = null;
                            detailScroll = Vector2.zero;
                            repaintCallback?.Invoke();
                        });
                    }
                    menu.ShowAsContext();
                }

                GUI.backgroundColor = prevBg;
            }
        }

        private void DrawDetailAssetsList(Rect bodyRect, DetailViewCache cache)
        {
            const float rowH = 20f;
            const float sectionH = 20f;

            List<VFSBuildAssetNode> primary = cache.FilteredPrimaryAssets;
            List<VFSBuildAssetNode> inlined = cache.FilteredInlinedAssets;
            bool hasPrimary = primary.Count > 0;
            bool hasInlined = inlined.Count > 0;

            if (!hasPrimary && !hasInlined)
            {
                GUI.Label(new Rect(bodyRect.x + 12f, bodyRect.y + 12f, bodyRect.width - 24f, 20f),
                    "当前类型筛选下无匹配资产。", EditorStyles.centeredGreyMiniLabel);
                return;
            }

            float y = 2f;
            float primaryHeaderY = y;
            float primaryListY = 0f;
            if (hasPrimary)
            {
                y += sectionH;
                primaryListY = y;
                y += primary.Count * rowH;
            }

            float inlinedHeaderY = 0f;
            float inlinedListY = 0f;
            if (hasInlined)
            {
                if (hasPrimary)
                    y += 6f;
                inlinedHeaderY = y;
                y += sectionH;
                inlinedListY = y;
                y += inlined.Count * rowH;
            }

            float contentHeight = y + 6f;
            var viewRect = new Rect(0f, 0f, Mathf.Max(100f, bodyRect.width - 16f), contentHeight);
            detailScroll = GUI.BeginScrollView(bodyRect, detailScroll, viewRect);

            float visMinY = detailScroll.y - rowH;
            float visMaxY = detailScroll.y + bodyRect.height + rowH;
            string filterSuffix = assetTypeFilter.HasValue ? $" · 仅看[{GetAssetTypeLabel(assetTypeFilter.Value)}]" : string.Empty;

            if (hasPrimary)
            {
                if (primaryHeaderY + sectionH >= visMinY && primaryHeaderY <= visMaxY)
                {
                    GUI.Label(
                        new Rect(8f, primaryHeaderY, viewRect.width - 16f, sectionH),
                        $"主资产{filterSuffix} ({primary.Count} · {VFSUtility.FormatBytes(cache.FilteredPrimaryBytes)})",
                        EditorStyles.miniBoldLabel);
                }

                int firstIdx = Mathf.Clamp(Mathf.FloorToInt((visMinY - primaryListY) / rowH), 0, primary.Count);
                int lastIdx = Mathf.Clamp(Mathf.CeilToInt((visMaxY - primaryListY) / rowH), 0, primary.Count);
                for (int i = firstIdx; i < lastIdx; i++)
                {
                    DrawDetailAssetRow(new Rect(4f, primaryListY + i * rowH, viewRect.width - 8f, rowH), primary[i], isInlined: false, i);
                }
            }

            if (hasInlined)
            {
                if (inlinedHeaderY + sectionH >= visMinY && inlinedHeaderY <= visMaxY)
                {
                    GUI.Label(
                        new Rect(8f, inlinedHeaderY, viewRect.width - 16f, sectionH),
                        $"内联独占隐式依赖{filterSuffix} ({inlined.Count} · {VFSUtility.FormatBytes(cache.FilteredInlinedBytes)})",
                        EditorStyles.miniBoldLabel);
                }

                int firstIdx = Mathf.Clamp(Mathf.FloorToInt((visMinY - inlinedListY) / rowH), 0, inlined.Count);
                int lastIdx = Mathf.Clamp(Mathf.CeilToInt((visMaxY - inlinedListY) / rowH), 0, inlined.Count);
                for (int i = firstIdx; i < lastIdx; i++)
                {
                    DrawDetailAssetRow(new Rect(4f, inlinedListY + i * rowH, viewRect.width - 8f, rowH), inlined[i], isInlined: true, i);
                }
            }

            GUI.EndScrollView();
        }

        private void DrawDetailAssetRow(Rect rowRect, VFSBuildAssetNode asset, bool isInlined, int index)
        {
            EnsureDetailStyles();

            bool matchesSearch = !string.IsNullOrEmpty(searchText) && AssetMatchesSearch(asset, searchText);
            if (matchesSearch)
            {
                Color matchBg = EditorGUIUtility.isProSkin
                    ? new Color(0.45f, 0.36f, 0.12f, 0.55f)
                    : new Color(1.00f, 0.90f, 0.45f, 0.60f);
                EditorGUI.DrawRect(rowRect, matchBg);
            }
            else if ((index & 1) == 1)
            {
                Color alt = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.03f) : new Color(0f, 0f, 0f, 0.03f);
                EditorGUI.DrawRect(rowRect, alt);
            }

            const float pingBtnW = 46f;
            const float sizeW = 74f;
            const float typeW = 44f;
            float x = rowRect.x + (isInlined ? 14f : 4f);

            Texture icon = !string.IsNullOrEmpty(asset.UnityAssetPath) ? AssetDatabase.GetCachedIcon(asset.UnityAssetPath) : null;
            if (icon != null)
            {
                GUI.DrawTexture(new Rect(x, rowRect.y + 2f, 16f, 16f), icon, ScaleMode.ScaleToFit);
                x += 20f;
            }

            string prefix = isInlined ? "↳ " : string.Empty;
            string vfsSuffix = asset.VfsPaths.Count > 0 ? $"   [VFS: {string.Join(", ", asset.VfsPaths)}]" : string.Empty;
            float textW = Mathf.Max(60f, rowRect.xMax - x - typeW - sizeW - pingBtnW - 14f);
            var textRect = new Rect(x, rowRect.y + 1f, textW, rowRect.height - 2f);
            GUI.Label(textRect, $"{prefix}{asset.UnityAssetPath}{vfsSuffix}", EditorStyles.miniLabel);

            string typeLabel = GetAssetTypeLabel(ClassifyAssetTypeGroup(asset));
            Color prevColor = GUI.color;
            GUI.color = new Color(prevColor.r, prevColor.g, prevColor.b, 0.70f);
            GUI.Label(new Rect(rowRect.xMax - pingBtnW - sizeW - typeW - 10f, rowRect.y + 1f, typeW, rowRect.height - 2f),
                typeLabel, centerSubtleMiniStyle);
            GUI.color = prevColor;

            GUI.Label(new Rect(rowRect.xMax - pingBtnW - sizeW - 6f, rowRect.y + 1f, sizeW, rowRect.height - 2f),
                VFSUtility.FormatBytes(asset.FileSizeBytes), GetRightMiniStyle());

            var pingRect = new Rect(rowRect.xMax - pingBtnW - 2f, rowRect.y + 2f, pingBtnW, rowRect.height - 4f);
            if (GUI.Button(pingRect, "定位", EditorStyles.miniButton) ||
                (Event.current.type == EventType.MouseDown && Event.current.button == 0 && textRect.Contains(Event.current.mousePosition)))
            {
                PingAsset(asset.UnityAssetPath);
                if (Event.current.type == EventType.MouseDown)
                    Event.current.Use();
            }
        }

        private void DrawDetailPackageLinksList(Rect bodyRect, List<string> packageNames, string emptyHint)
        {
            if (packageNames == null || packageNames.Count == 0)
            {
                GUI.Label(new Rect(bodyRect.x + 12f, bodyRect.y + 12f, bodyRect.width - 24f, 20f), emptyHint, EditorStyles.centeredGreyMiniLabel);
                return;
            }

            const float rowH = 22f;
            const float startY = 3f;
            var viewRect = new Rect(0f, 0f, Mathf.Max(100f, bodyRect.width - 16f), packageNames.Count * rowH + 6f);
            detailScroll = GUI.BeginScrollView(bodyRect, detailScroll, viewRect);

            float visMinY = detailScroll.y - rowH;
            float visMaxY = detailScroll.y + bodyRect.height + rowH;
            int firstIdx = Mathf.Clamp(Mathf.FloorToInt((visMinY - startY) / rowH), 0, packageNames.Count);
            int lastIdx = Mathf.Clamp(Mathf.CeilToInt((visMaxY - startY) / rowH), 0, packageNames.Count);

            for (int i = firstIdx; i < lastIdx; i++)
            {
                string pkgName = packageNames[i];
                var rowRect = new Rect(4f, startY + i * rowH, viewRect.width - 8f, rowH);
                if ((i & 1) == 1)
                {
                    Color alt = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.03f) : new Color(0f, 0f, 0f, 0.03f);
                    EditorGUI.DrawRect(rowRect, alt);
                }

                snapshot.RowByName.TryGetValue(pkgName, out PackageRowModel targetModel);
                float x = rowRect.x + 4f;
                if (targetModel?.Icon != null)
                {
                    GUI.DrawTexture(new Rect(x, rowRect.y + 3f, 16f, 16f), targetModel.Icon, ScaleMode.ScaleToFit);
                    x += 20f;
                }

                const float jumpBtnW = 58f;
                const float sizeW = 74f;
                const float tagW = 84f;

                string label = targetModel != null && !string.Equals(targetModel.DisplayTitle, pkgName, StringComparison.OrdinalIgnoreCase)
                    ? $"{targetModel.DisplayTitle}   ({pkgName})"
                    : pkgName;

                float textW = Mathf.Max(60f, rowRect.xMax - x - tagW - sizeW - jumpBtnW - 14f);
                var clickRect = new Rect(x, rowRect.y + 2f, textW, rowRect.height - 4f);
                GUI.Label(clickRect, label, EditorStyles.miniLabel);

                if (targetModel != null)
                {
                    Color prev = GUI.color;
                    GUI.color = targetModel.CategoryColor;
                    GUI.Label(new Rect(rowRect.xMax - jumpBtnW - sizeW - tagW - 10f, rowRect.y + 2f, tagW, rowRect.height - 4f),
                        targetModel.CategoryShortLabel, EditorStyles.miniBoldLabel);
                    GUI.color = prev;

                    GUI.Label(new Rect(rowRect.xMax - jumpBtnW - sizeW - 6f, rowRect.y + 2f, sizeW, rowRect.height - 4f),
                        VFSUtility.FormatBytes(targetModel.Package.EstimatedSourceBytes), GetRightMiniStyle());
                }

                var jumpRect = new Rect(rowRect.xMax - jumpBtnW - 2f, rowRect.y + 2f, jumpBtnW, rowRect.height - 4f);
                if (GUI.Button(jumpRect, "跳转 →", EditorStyles.miniButton) ||
                    (Event.current.type == EventType.MouseDown && Event.current.button == 0 && clickRect.Contains(Event.current.mousePosition)))
                {
                    JumpToPackage(pkgName);
                    if (Event.current.type == EventType.MouseDown)
                        Event.current.Use();
                }
            }

            GUI.EndScrollView();
        }

        private static AssetTypeGroup ClassifyAssetTypeGroup(VFSBuildAssetNode asset)
        {
            if (asset == null)
                return AssetTypeGroup.Other;

            if (asset.Category == VFSBuildAssetCategory.Scene)
                return AssetTypeGroup.Scene;
            if (asset.Category == VFSBuildAssetCategory.CustomShader)
                return AssetTypeGroup.Shader;

            string ext = !string.IsNullOrEmpty(asset.UnityAssetPath) ? Path.GetExtension(asset.UnityAssetPath) : string.Empty;
            if (!string.IsNullOrEmpty(ext) && ExtensionToTypeGroup.TryGetValue(ext, out AssetTypeGroup group))
                return group;

            // .asset 文件常见包含 Texture2D/Cubemap/Mesh 等原生资源，按主资产类型细分以避免混入「其他」
            if (string.Equals(ext, ".asset", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(asset.UnityAssetPath))
            {
                if (AssetExtTypeCache.TryGetValue(asset.UnityAssetPath, out AssetTypeGroup cached))
                    return cached;

                AssetTypeGroup resolved = AssetTypeGroup.Other;
                Type mainType = AssetDatabase.GetMainAssetTypeAtPath(asset.UnityAssetPath);
                if (mainType != null)
                {
                    if (typeof(Texture).IsAssignableFrom(mainType))
                        resolved = AssetTypeGroup.Texture;
                    else if (typeof(Mesh).IsAssignableFrom(mainType))
                        resolved = AssetTypeGroup.Model;
                    else if (typeof(Material).IsAssignableFrom(mainType))
                        resolved = AssetTypeGroup.Material;
                    else if (typeof(AudioClip).IsAssignableFrom(mainType))
                        resolved = AssetTypeGroup.Audio;
                    else if (typeof(AnimationClip).IsAssignableFrom(mainType))
                        resolved = AssetTypeGroup.Animation;
                }

                AssetExtTypeCache[asset.UnityAssetPath] = resolved;
                return resolved;
            }

            return AssetTypeGroup.Other;
        }

        private static string GetAssetTypeLabel(AssetTypeGroup group)
        {
            switch (group)
            {
                case AssetTypeGroup.Texture: return "贴图";
                case AssetTypeGroup.Model: return "模型";
                case AssetTypeGroup.Material: return "材质";
                case AssetTypeGroup.Prefab: return "预制体";
                case AssetTypeGroup.Animation: return "动画";
                case AssetTypeGroup.Audio: return "音频";
                case AssetTypeGroup.Scene: return "场景";
                case AssetTypeGroup.Shader: return "Shader";
                case AssetTypeGroup.Video: return "视频";
                default: return "其他";
            }
        }

        private static void EnsureDetailStyles()
        {
            if (centerSubtleMiniStyle == null)
            {
                centerSubtleMiniStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleCenter
                };
            }
            if (chipButtonStyle == null)
            {
                chipButtonStyle = new GUIStyle(EditorStyles.miniButton)
                {
                    fontSize = 10,
                    padding = new RectOffset(5, 5, 1, 1)
                };
            }
            if (chipActiveButtonStyle == null)
            {
                chipActiveButtonStyle = new GUIStyle(chipButtonStyle)
                {
                    fontStyle = FontStyle.Bold
                };
            }
        }

        private void JumpToPackage(string packageName)
        {
            if (string.IsNullOrEmpty(packageName) || snapshot == null)
                return;

            if (!tableView.TrySelectPackage(packageName))
            {
                // 若目标包当前被筛选隐藏，自动清空筛选再精准定位
                categoryFilter = FilterCategory.All;
                searchText = string.Empty;
                RefreshTableFilter(packageName);
            }
            repaintCallback?.Invoke();
        }

        private void RefreshTableFilter(string preferredSelection)
        {
            if (snapshot == null || tableView == null)
                return;

            var matched = new List<PackageRowModel>(snapshot.Rows.Count);
            for (int i = 0; i < snapshot.Rows.Count; i++)
            {
                PackageRowModel row = snapshot.Rows[i];
                if (!MatchesCategory(row, categoryFilter))
                    continue;
                if (!MatchesSearch(row, searchText))
                    continue;
                matched.Add(row);
            }

            tableView.SetFilteredRows(matched, preferredSelection);
        }

        private static bool MatchesCategory(PackageRowModel row, FilterCategory filter)
        {
            switch (filter)
            {
                case FilterCategory.All:
                    return true;
                case FilterCategory.SharedAll:
                    return row.IsShared;
                case FilterCategory.ResidentOrCycle:
                    return row.IsResidentOrCycle;
                default:
                    return row.PrimaryCategory == filter;
            }
        }

        private static bool MatchesSearch(PackageRowModel row, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return true;

            string q = query.Trim();
            if (row.Package.PackageName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                row.DisplayTitle.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (row.Package.GroupingTag != null && row.Package.GroupingTag.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            for (int i = 0; i < row.Package.Assets.Count; i++)
            {
                if (AssetMatchesSearch(row.Package.Assets[i], q))
                    return true;
            }

            for (int i = 0; i < row.Package.InlinedImplicitAssets.Count; i++)
            {
                if (AssetMatchesSearch(row.Package.InlinedImplicitAssets[i], q))
                    return true;
            }

            return false;
        }

        private static bool AssetMatchesSearch(VFSBuildAssetNode asset, string q)
        {
            if (asset.UnityAssetPath != null && asset.UnityAssetPath.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            for (int i = 0; i < asset.VfsPaths.Count; i++)
            {
                if (asset.VfsPaths[i].IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static void PingAsset(string unityAssetPath)
        {
            if (string.IsNullOrEmpty(unityAssetPath))
                return;
            UnityEngine.Object obj = AssetDatabase.LoadMainAssetAtPath(unityAssetPath);
            if (obj != null)
                EditorGUIUtility.PingObject(obj);
        }

        private static GUIStyle GetDetailHeaderStyle()
        {
            if (detailHeaderStyle == null)
                detailHeaderStyle = new GUIStyle(EditorStyles.boldLabel) { alignment = TextAnchor.MiddleLeft };
            return detailHeaderStyle;
        }

        private static GUIStyle GetRightMiniStyle()
        {
            if (rightMiniStyle == null)
                rightMiniStyle = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
            return rightMiniStyle;
        }

        private static float CalcLabelWidth(string text) => EditorStyles.miniLabel.CalcSize(new GUIContent(text)).x + 2f;
        private static float CalcBoldLabelWidth(string text) => EditorStyles.miniBoldLabel.CalcSize(new GUIContent(text)).x + 2f;
    }
}
