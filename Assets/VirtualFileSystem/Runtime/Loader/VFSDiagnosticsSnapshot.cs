using System.Collections.Generic;

namespace Nova.VFS
{
    public readonly struct VFSPackageSnapshot
    {
        public string PackageName { get; }
        public VFSPackageType PackageType { get; }
        public VFSStatus Status { get; }
        public int RefCount { get; }
        public ulong Size { get; }
        public bool IsResident { get; }
        public string[] Dependencies { get; }

        public VFSPackageSnapshot(
            string packageName,
            VFSPackageType packageType,
            VFSStatus status,
            int refCount,
            ulong size,
            bool isResident,
            string[] dependencies)
        {
            PackageName = packageName;
            PackageType = packageType;
            Status = status;
            RefCount = refCount;
            Size = size;
            IsResident = isResident;
            Dependencies = dependencies;
        }
    }

    public readonly struct VFSAssetSnapshot
    {
        public string VfsPath { get; }
        public string Guid { get; }
        public VFSAssetKind Kind { get; }
        public string PackageName { get; }
        public VFSStatus Status { get; }
        public int RefCount { get; }

        public VFSAssetSnapshot(
            string vfsPath,
            string guid,
            VFSAssetKind kind,
            string packageName,
            VFSStatus status,
            int refCount)
        {
            VfsPath = vfsPath;
            Guid = guid;
            Kind = kind;
            PackageName = packageName;
            Status = status;
            RefCount = refCount;
        }
    }

    public readonly struct VFSSceneSnapshot
    {
        public string VfsPath { get; }
        public string SceneName { get; }
        public string PackageName { get; }
        public VFSStatus Status { get; }

        public VFSSceneSnapshot(string vfsPath, string sceneName, string packageName, VFSStatus status)
        {
            VfsPath = vfsPath;
            SceneName = sceneName;
            PackageName = packageName;
            Status = status;
        }
    }

    public sealed class VFSRuntimeSnapshot
    {
        public bool IsInitialized { get; }
        public string BackendName { get; }
        public VFSPlayMode PlayMode { get; }
        public string ManifestVersion { get; }
        public IReadOnlyList<VFSPackageSnapshot> Packages { get; }
        public IReadOnlyList<VFSAssetSnapshot> Assets { get; }
        public IReadOnlyList<VFSSceneSnapshot> Scenes { get; }

        public VFSRuntimeSnapshot(
            bool isInitialized,
            string backendName,
            VFSPlayMode playMode,
            string manifestVersion,
            IReadOnlyList<VFSPackageSnapshot> packages,
            IReadOnlyList<VFSAssetSnapshot> assets,
            IReadOnlyList<VFSSceneSnapshot> scenes)
        {
            IsInitialized = isInitialized;
            BackendName = backendName;
            PlayMode = playMode;
            ManifestVersion = manifestVersion;
            Packages = packages;
            Assets = assets;
            Scenes = scenes;
        }
    }
}
