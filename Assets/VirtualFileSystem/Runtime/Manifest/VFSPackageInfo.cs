using System;

namespace Nova.VFS
{
    /// <summary>
    /// 清单中的单个资源包元数据（统一描述 AssetBundle / SceneBundle / RawFile）。
    /// </summary>
    public sealed class VFSPackageInfo
    {
        public string PackageName { get; }
        public VFSPackageType PackageType { get; }
        public string Hash { get; }
        public ulong Size { get; }
        public bool IsResident { get; }
        public string[] Dependencies { get; }

        /// <summary>
        /// 磁盘与远端存储文件名：{PackageName}_{Hash}.pkg，天然支持多版本缓存共存。
        /// </summary>
        public string FileName => VFSPaths.GetPackageFileName(PackageName, Hash);

        public VFSPackageInfo(
            string packageName,
            VFSPackageType packageType,
            string hash,
            ulong size,
            bool isResident,
            string[] dependencies)
        {
            if (string.IsNullOrWhiteSpace(packageName))
                throw new ArgumentException("包名称不能为空。", nameof(packageName));

            PackageName = packageName;
            PackageType = packageType;
            Hash = hash ?? string.Empty;
            Size = size;
            IsResident = isResident;
            Dependencies = dependencies ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// 清单中单个对外可寻址资源的元数据。
    /// </summary>
    public sealed class VFSAssetInfo
    {
        public string VfsPath { get; }
        public string Guid { get; }
        public string UnityAssetPath { get; }
        public VFSAssetKind Kind { get; }
        public string PackageName { get; }

        public VFSAssetInfo(
            string vfsPath,
            string guid,
            string unityAssetPath,
            VFSAssetKind kind,
            string packageName)
        {
            VfsPath = VFSUtility.NormalizeVfsPath(vfsPath);
            Guid = guid ?? string.Empty;
            UnityAssetPath = VFSUtility.NormalizeUnityPath(unityAssetPath);
            Kind = kind;
            PackageName = packageName ?? string.Empty;
        }
    }
}
