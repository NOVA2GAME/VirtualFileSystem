using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 运行时版本清单。
    /// 运行时以紧凑二进制加载，提供路径与 GUID 的 O(1) 不区分大小写索引；
    /// 构建期同步导出可读 XML 报告便于研发排查与 Diff。
    /// </summary>
    public sealed class VFSManifest
    {
        public const string BuiltinShadersPackageName = "vfs_builtin_shaders";
        public const string CustomShadersPackageName = "vfs_custom_shaders";
        public const string MonoScriptsPackageName = "vfs_monoscripts";

        private static readonly byte[] MagicHeader = { (byte)'V', (byte)'F', (byte)'S', (byte)'M' };
        private const ushort BinaryFormatVersion = 1;

        private readonly List<VFSPackageInfo> packages = new List<VFSPackageInfo>();
        private readonly List<VFSAssetInfo> assets = new List<VFSAssetInfo>();

        private readonly Dictionary<string, VFSPackageInfo> packageByName =
            new Dictionary<string, VFSPackageInfo>(StringComparer.OrdinalIgnoreCase);
        // 双表只读索引：普通资产/场景与 RawFile 分表，支持同一路径/GUID 同时提供 Unity 资产与原始字节文件
        private readonly Dictionary<string, VFSAssetInfo> assetByPath =
            new Dictionary<string, VFSAssetInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, VFSAssetInfo> assetByGuid =
            new Dictionary<string, VFSAssetInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, VFSAssetInfo> rawAssetByPath =
            new Dictionary<string, VFSAssetInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, VFSAssetInfo> rawAssetByGuid =
            new Dictionary<string, VFSAssetInfo>(StringComparer.OrdinalIgnoreCase);

        public string AppVersion { get; }
        public string Version { get; }
        public long BuildTimestampUtc { get; }
        public IReadOnlyList<VFSPackageInfo> Packages => packages;
        public IReadOnlyList<VFSAssetInfo> Assets => assets;

        public VFSManifest(
            string version,
            long buildTimestampUtc,
            IEnumerable<VFSPackageInfo> packageList,
            IEnumerable<VFSAssetInfo> assetList,
            string appVersion = null)
        {
            AppVersion = string.IsNullOrWhiteSpace(appVersion)
                ? VFSPaths.CurrentAppVersion
                : VFSVersion.NormalizeAppVersion(appVersion);
            Version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
            BuildTimestampUtc = buildTimestampUtc;

            if (packageList != null)
            {
                foreach (VFSPackageInfo pkg in packageList)
                {
                    if (pkg == null)
                        continue;
                    if (packageByName.ContainsKey(pkg.PackageName))
                        throw new InvalidDataException($"清单中存在重复的包名: {pkg.PackageName}");

                    packages.Add(pkg);
                    packageByName.Add(pkg.PackageName, pkg);
                }
            }

            if (assetList != null)
            {
                foreach (VFSAssetInfo asset in assetList)
                {
                    if (asset == null)
                        continue;
                    if (string.IsNullOrEmpty(asset.VfsPath))
                        throw new InvalidDataException("清单中存在空的 VFS 路径。");

                    Dictionary<string, VFSAssetInfo> pathTable = asset.Kind == VFSAssetKind.RawFile
                        ? rawAssetByPath
                        : assetByPath;
                    Dictionary<string, VFSAssetInfo> guidTable = asset.Kind == VFSAssetKind.RawFile
                        ? rawAssetByGuid
                        : assetByGuid;

                    if (pathTable.ContainsKey(asset.VfsPath))
                        throw new InvalidDataException($"清单中存在重复的 VFS 路径（不区分大小写）: {asset.VfsPath}");

                    assets.Add(asset);
                    pathTable.Add(asset.VfsPath, asset);

                    if (!string.IsNullOrEmpty(asset.Guid) && !guidTable.ContainsKey(asset.Guid))
                        guidTable.Add(asset.Guid, asset);
                }
            }
        }

        public bool TryGetAssetByPath(string vfsPath, out VFSAssetInfo asset)
        {
            string normalized = VFSUtility.NormalizeVfsPath(vfsPath);
            if (string.IsNullOrEmpty(normalized))
            {
                asset = null;
                return false;
            }
            return assetByPath.TryGetValue(normalized, out asset) ||
                   rawAssetByPath.TryGetValue(normalized, out asset);
        }

        public bool TryGetAssetByPath(string vfsPath, bool rawFile, out VFSAssetInfo asset)
        {
            string normalized = VFSUtility.NormalizeVfsPath(vfsPath);
            if (string.IsNullOrEmpty(normalized))
            {
                asset = null;
                return false;
            }
            return rawFile
                ? rawAssetByPath.TryGetValue(normalized, out asset)
                : assetByPath.TryGetValue(normalized, out asset);
        }

        public bool TryGetAllAssetsByPath(string vfsPath, List<VFSAssetInfo> output)
        {
            string normalized = VFSUtility.NormalizeVfsPath(vfsPath);
            if (string.IsNullOrEmpty(normalized))
                return false;

            bool found = false;
            if (assetByPath.TryGetValue(normalized, out VFSAssetInfo unityAsset))
            {
                output?.Add(unityAsset);
                found = true;
            }
            if (rawAssetByPath.TryGetValue(normalized, out VFSAssetInfo rawAsset))
            {
                output?.Add(rawAsset);
                found = true;
            }
            return found;
        }

        public bool TryGetAssetByGuid(string guid, out VFSAssetInfo asset)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                asset = null;
                return false;
            }
            string trimmed = guid.Trim();
            return assetByGuid.TryGetValue(trimmed, out asset) ||
                   rawAssetByGuid.TryGetValue(trimmed, out asset);
        }

        public bool TryGetAssetByGuid(string guid, bool rawFile, out VFSAssetInfo asset)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                asset = null;
                return false;
            }
            string trimmed = guid.Trim();
            return rawFile
                ? rawAssetByGuid.TryGetValue(trimmed, out asset)
                : assetByGuid.TryGetValue(trimmed, out asset);
        }

        public bool TryGetPackage(string packageName, out VFSPackageInfo package)
        {
            if (string.IsNullOrWhiteSpace(packageName))
            {
                package = null;
                return false;
            }
            return packageByName.TryGetValue(packageName.Trim(), out package);
        }

        /// <summary>
        /// 按虚拟目录/磁盘前缀枚举去重后的 VFS 逻辑路径（不区分大小写，结果按字典序稳定返回）。
        /// 传入空字符串表示列出全部资产。
        /// </summary>
        public List<string> GetAssetPathsByPrefix(string vfsFolderPrefix, bool recursive = true)
        {
            string normalized = VFSUtility.NormalizeVfsPath(vfsFolderPrefix);
            string dirPrefix = string.IsNullOrEmpty(normalized) ? string.Empty : normalized + "/";

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            for (int i = 0; i < assets.Count; i++)
            {
                string path = assets[i].VfsPath;
                if (!MatchesPrefix(path, dirPrefix, recursive))
                    continue;
                if (seen.Add(path))
                    result.Add(path);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        public List<VFSAssetInfo> GetAssetsByPrefix(string vfsFolderPrefix, bool recursive = true)
        {
            string normalized = VFSUtility.NormalizeVfsPath(vfsFolderPrefix);
            string dirPrefix = string.IsNullOrEmpty(normalized) ? string.Empty : normalized + "/";

            var result = new List<VFSAssetInfo>();
            for (int i = 0; i < assets.Count; i++)
            {
                VFSAssetInfo info = assets[i];
                if (MatchesPrefix(info.VfsPath, dirPrefix, recursive))
                    result.Add(info);
            }

            result.Sort((a, b) =>
            {
                int cmp = string.Compare(a.VfsPath, b.VfsPath, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.Kind.CompareTo(b.Kind);
            });
            return result;
        }

        private static bool MatchesPrefix(string path, string dirPrefix, bool recursive)
        {
            if (string.IsNullOrEmpty(dirPrefix))
                return recursive || path.IndexOf('/') < 0;

            if (!path.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!recursive && path.IndexOf('/', dirPrefix.Length) >= 0)
                return false;

            return true;
        }

        public List<VFSPackageInfo> GetResidentPackages()
        {
            var result = new List<VFSPackageInfo>();
            for (int i = 0; i < packages.Count; i++)
            {
                if (packages[i].IsResident)
                    result.Add(packages[i]);
            }
            return result;
        }

        /// <summary>
        /// 获取指定包的全部传递依赖（按依赖优先顺序返回，自动防环）。
        /// </summary>
        public List<VFSPackageInfo> GetAllDependencies(string packageName, bool includeSelf = false)
        {
            var result = new List<VFSPackageInfo>();
            if (!TryGetPackage(packageName, out VFSPackageInfo root))
                return result;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectDependenciesDfs(root, visited, result, includeSelf, isRoot: true);
            return result;
        }

        private void CollectDependenciesDfs(
            VFSPackageInfo current,
            HashSet<string> visited,
            List<VFSPackageInfo> output,
            bool includeSelf,
            bool isRoot)
        {
            if (!visited.Add(current.PackageName))
                return;

            string[] deps = current.Dependencies;
            for (int i = 0; i < deps.Length; i++)
            {
                if (TryGetPackage(deps[i], out VFSPackageInfo depPkg))
                    CollectDependenciesDfs(depPkg, visited, output, includeSelf, isRoot: false);
            }

            if (!isRoot || includeSelf)
                output.Add(current);
        }

        public ulong ComputeTotalPackageSize()
        {
            ulong total = 0;
            for (int i = 0; i < packages.Count; i++)
                total += packages[i].Size;
            return total;
        }

        /// <summary>
        /// 序列化为紧凑二进制格式，供运行时快速零冗余解析。
        /// </summary>
        public byte[] ToBinary()
        {
            using (var ms = new MemoryStream(Math.Max(1024, packages.Count * 96 + assets.Count * 96)))
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MagicHeader);
                writer.Write(BinaryFormatVersion);
                writer.Write(AppVersion ?? string.Empty);
                writer.Write(Version ?? string.Empty);

                writer.Write(packages.Count);
                for (int i = 0; i < packages.Count; i++)
                {
                    VFSPackageInfo pkg = packages[i];
                    writer.Write(pkg.PackageName);
                    writer.Write((byte)pkg.PackageType);
                    writer.Write(pkg.Hash);
                    writer.Write(pkg.Size);
                    writer.Write(pkg.IsResident);
                    writer.Write(pkg.Dependencies.Length);
                    for (int d = 0; d < pkg.Dependencies.Length; d++)
                        writer.Write(pkg.Dependencies[d]);
                }

                writer.Write(assets.Count);
                for (int i = 0; i < assets.Count; i++)
                {
                    VFSAssetInfo asset = assets[i];
                    writer.Write(asset.VfsPath);
                    writer.Write(asset.Guid);
                    writer.Write(asset.UnityAssetPath);
                    writer.Write((byte)asset.Kind);
                    writer.Write(asset.PackageName);
                }

                writer.Flush();
                return ms.ToArray();
            }
        }

        /// <summary>
        /// 从紧凑二进制反序列化清单并校验格式完整性。
        /// </summary>
        public static VFSManifest FromBinary(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 8)
                throw new InvalidDataException("清单二进制数据为空或长度不足。");

            using (var ms = new MemoryStream(bytes, writable: false))
            using (var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
            {
                byte[] magic = reader.ReadBytes(4);
                for (int i = 0; i < 4; i++)
                {
                    if (magic[i] != MagicHeader[i])
                        throw new InvalidDataException("清单魔数校验失败，文件不是有效的 VFS 二进制清单。");
                }

                ushort formatVersion = reader.ReadUInt16();
                if (formatVersion != BinaryFormatVersion)
                    throw new InvalidDataException($"不支持的清单格式版本: {formatVersion}（期望 {BinaryFormatVersion}）。");

                string appVersion = reader.ReadString();
                string version = reader.ReadString();
                const long timestamp = 0L;

                int pkgCount = reader.ReadInt32();
                if (pkgCount < 0)
                    throw new InvalidDataException("清单包数量无效。");

                var pkgList = new List<VFSPackageInfo>(pkgCount);
                for (int i = 0; i < pkgCount; i++)
                {
                    string name = reader.ReadString();
                    var type = (VFSPackageType)reader.ReadByte();
                    string hash = reader.ReadString();
                    ulong size = reader.ReadUInt64();
                    bool isResident = reader.ReadBoolean();
                    int depCount = reader.ReadInt32();
                    if (depCount < 0)
                        throw new InvalidDataException($"包 {name} 依赖数量无效。");

                    string[] deps = depCount == 0 ? Array.Empty<string>() : new string[depCount];
                    for (int d = 0; d < depCount; d++)
                        deps[d] = reader.ReadString();

                    pkgList.Add(new VFSPackageInfo(name, type, hash, size, isResident, deps));
                }

                int assetCount = reader.ReadInt32();
                if (assetCount < 0)
                    throw new InvalidDataException("清单资源数量无效。");

                var assetList = new List<VFSAssetInfo>(assetCount);
                for (int i = 0; i < assetCount; i++)
                {
                    string vfsPath = reader.ReadString();
                    string guid = reader.ReadString();
                    string unityPath = reader.ReadString();
                    var kind = (VFSAssetKind)reader.ReadByte();
                    string pkgName = reader.ReadString();
                    assetList.Add(new VFSAssetInfo(vfsPath, guid, unityPath, kind, pkgName));
                }

                return new VFSManifest(version, timestamp, pkgList, assetList, appVersion);
            }
        }

        /// <summary>
        /// 导出人类可读 XML 报告，供研发排查、版本对比与审查。
        /// </summary>
        public string ToXmlReport(string buildMachineId = null)
        {
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                NewLineChars = "\n"
            };

            using (var ms = new MemoryStream())
            {
                using (var writer = XmlWriter.Create(ms, settings))
                {
                    writer.WriteStartDocument();
                    writer.WriteStartElement("VFSManifestReport");
                    writer.WriteAttributeString("AppVersion", AppVersion);
                    writer.WriteAttributeString("ResVersion", Version);
                    long effectiveTimestamp = BuildTimestampUtc > 0
                        ? BuildTimestampUtc
                        : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    string buildTime = DateTimeOffset.FromUnixTimeSeconds(effectiveTimestamp)
                        .ToLocalTime()
                        .ToString("yyyyMMdd-HHmmss");
                    writer.WriteAttributeString("BuildTime", buildTime);
                    if (!string.IsNullOrWhiteSpace(buildMachineId))
                        writer.WriteAttributeString("BuildMachineId", buildMachineId.Trim());
                    writer.WriteAttributeString("PackageCount", packages.Count.ToString());
                    writer.WriteAttributeString("AssetCount", assets.Count.ToString());
                    writer.WriteAttributeString("TotalBytes", ComputeTotalPackageSize().ToString());
                    writer.WriteAttributeString("TotalSizeFormatted", VFSUtility.FormatBytes(ComputeTotalPackageSize()));

                    writer.WriteStartElement("Packages");
                    for (int i = 0; i < packages.Count; i++)
                    {
                        VFSPackageInfo pkg = packages[i];
                        writer.WriteStartElement("Package");
                        writer.WriteAttributeString("Name", pkg.PackageName);
                        writer.WriteAttributeString("Type", pkg.PackageType.ToString());
                        writer.WriteAttributeString("Hash", pkg.Hash);
                        writer.WriteAttributeString("Size", pkg.Size.ToString());
                        writer.WriteAttributeString("SizeFormatted", VFSUtility.FormatBytes(pkg.Size));
                        if (pkg.IsResident)
                            writer.WriteAttributeString("Resident", "true");

                        for (int d = 0; d < pkg.Dependencies.Length; d++)
                        {
                            writer.WriteStartElement("Dependency");
                            writer.WriteAttributeString("Name", pkg.Dependencies[d]);
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();

                    writer.WriteStartElement("Assets");
                    for (int i = 0; i < assets.Count; i++)
                    {
                        VFSAssetInfo asset = assets[i];
                        writer.WriteStartElement("Asset");
                        writer.WriteAttributeString("VfsPath", asset.VfsPath);
                        writer.WriteAttributeString("Kind", asset.Kind.ToString());
                        writer.WriteAttributeString("Guid", asset.Guid);
                        writer.WriteAttributeString("Package", asset.PackageName);
                        writer.WriteAttributeString("UnityPath", asset.UnityAssetPath);
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();

                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                }

                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
