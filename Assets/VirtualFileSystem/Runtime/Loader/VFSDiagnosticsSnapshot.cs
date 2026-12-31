using System;
using System.Collections.Generic;

namespace Nova.VFS
{
    public enum VFSPackageSource : byte
    {
        Unknown = 0,
        BuildIn = 1,
        Persistent = 2,
        Editor = 3
    }

    public enum VFSPackageDiskLocation : byte
    {
        Missing = 0,
        BuildIn = 1,
        Persistent = 2
    }

    public enum VFSHandleOperationKind : byte
    {
        LoadAsset = 0,
        LoadSubAsset = 1,
        LoadAllSubAssets = 2,
        LoadRawFile = 3,
        Instantiate = 4,
        CloneSelfHeal = 5
    }

    public enum VFSDiagnosticEventLevel : byte
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public readonly struct VFSPackageSnapshot
    {
        public string PackageName { get; }
        public VFSPackageType PackageType { get; }
        public VFSStatus Status { get; }
        public int RefCount { get; }
        public ulong Size { get; }
        public bool IsResident { get; }
        public string[] Dependencies { get; }
        public VFSPackageSource Source { get; }
        public float IdleSeconds { get; }
        public float IdleUnloadRemainingSeconds { get; }
        public string[] HeldBy { get; }

        public VFSPackageSnapshot(
            string packageName,
            VFSPackageType packageType,
            VFSStatus status,
            int refCount,
            ulong size,
            bool isResident,
            string[] dependencies)
            : this(
                packageName,
                packageType,
                status,
                refCount,
                size,
                isResident,
                dependencies,
                VFSPackageSource.Unknown,
                0f,
                -1f,
                Array.Empty<string>())
        {
        }

        public VFSPackageSnapshot(
            string packageName,
            VFSPackageType packageType,
            VFSStatus status,
            int refCount,
            ulong size,
            bool isResident,
            string[] dependencies,
            VFSPackageSource source,
            float idleSeconds,
            float idleUnloadRemainingSeconds,
            string[] heldBy)
        {
            PackageName = packageName;
            PackageType = packageType;
            Status = status;
            RefCount = refCount;
            Size = size;
            IsResident = isResident;
            Dependencies = dependencies ?? Array.Empty<string>();
            Source = source;
            IdleSeconds = idleSeconds;
            IdleUnloadRemainingSeconds = idleUnloadRemainingSeconds;
            HeldBy = heldBy ?? Array.Empty<string>();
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

    public readonly struct VFSHandleSnapshot
    {
        public long HandleId { get; }
        public VFSHandleOperationKind OperationKind { get; }
        public bool IsAsync { get; }
        public string VfsPath { get; }
        public string PackageName { get; }
        public string TargetTypeName { get; }
        public VFSStatus Status { get; }
        public float AliveSeconds { get; }
        public string InstanceName { get; }
        public bool InstanceActive { get; }
        public bool IsNewSinceBaseline { get; }

        public VFSHandleSnapshot(
            long handleId,
            VFSHandleOperationKind operationKind,
            bool isAsync,
            string vfsPath,
            string packageName,
            string targetTypeName,
            VFSStatus status,
            float aliveSeconds,
            string instanceName,
            bool instanceActive,
            bool isNewSinceBaseline)
        {
            HandleId = handleId;
            OperationKind = operationKind;
            IsAsync = isAsync;
            VfsPath = vfsPath ?? string.Empty;
            PackageName = packageName ?? string.Empty;
            TargetTypeName = targetTypeName ?? string.Empty;
            Status = status;
            AliveSeconds = aliveSeconds;
            InstanceName = instanceName ?? string.Empty;
            InstanceActive = instanceActive;
            IsNewSinceBaseline = isNewSinceBaseline;
        }
    }

    public readonly struct VFSDiskPackageItem
    {
        public string PackageName { get; }
        public string FileName { get; }
        public VFSPackageType PackageType { get; }
        public ulong Size { get; }
        public VFSPackageDiskLocation Location { get; }
        public bool IsResident { get; }
        public bool IsLoadedInMemory { get; }

        public VFSDiskPackageItem(
            string packageName,
            string fileName,
            VFSPackageType packageType,
            ulong size,
            VFSPackageDiskLocation location,
            bool isResident,
            bool isLoadedInMemory)
        {
            PackageName = packageName ?? string.Empty;
            FileName = fileName ?? string.Empty;
            PackageType = packageType;
            Size = size;
            Location = location;
            IsResident = isResident;
            IsLoadedInMemory = isLoadedInMemory;
        }
    }

    public sealed class VFSDiskCoverageSnapshot
    {
        public static readonly VFSDiskCoverageSnapshot Empty = new VFSDiskCoverageSnapshot(
            isComputed: false,
            totalManifestPackages: 0,
            totalManifestBytes: 0UL,
            buildInPackages: 0,
            buildInBytes: 0UL,
            persistentActivePackages: 0,
            persistentActiveBytes: 0UL,
            missingPackages: 0,
            missingBytes: 0UL,
            persistentTotalBytes: 0UL,
            persistentReclaimableBytes: 0UL,
            persistentDownloadTempBytes: 0UL,
            persistentReclaimableFileCount: 0,
            packages: Array.Empty<VFSDiskPackageItem>());

        public bool IsComputed { get; }
        public int TotalManifestPackages { get; }
        public ulong TotalManifestBytes { get; }
        public int BuildInPackages { get; }
        public ulong BuildInBytes { get; }
        public int PersistentActivePackages { get; }
        public ulong PersistentActiveBytes { get; }
        public int MissingPackages { get; }
        public ulong MissingBytes { get; }
        public int LocalReadyPackages => BuildInPackages + PersistentActivePackages;
        public ulong LocalReadyBytes => BuildInBytes + PersistentActiveBytes;
        public float LocalReadyRatio => TotalManifestPackages > 0
            ? (float)LocalReadyPackages / TotalManifestPackages
            : (IsComputed ? 1f : 0f);
        public ulong PersistentTotalBytes { get; }
        public ulong PersistentReclaimableBytes { get; }
        public ulong PersistentDownloadTempBytes { get; }
        public int PersistentReclaimableFileCount { get; }
        public IReadOnlyList<VFSDiskPackageItem> Packages { get; }

        public VFSDiskCoverageSnapshot(
            bool isComputed,
            int totalManifestPackages,
            ulong totalManifestBytes,
            int buildInPackages,
            ulong buildInBytes,
            int persistentActivePackages,
            ulong persistentActiveBytes,
            int missingPackages,
            ulong missingBytes,
            ulong persistentTotalBytes,
            ulong persistentReclaimableBytes,
            ulong persistentDownloadTempBytes,
            int persistentReclaimableFileCount,
            IReadOnlyList<VFSDiskPackageItem> packages)
        {
            IsComputed = isComputed;
            TotalManifestPackages = totalManifestPackages;
            TotalManifestBytes = totalManifestBytes;
            BuildInPackages = buildInPackages;
            BuildInBytes = buildInBytes;
            PersistentActivePackages = persistentActivePackages;
            PersistentActiveBytes = persistentActiveBytes;
            MissingPackages = missingPackages;
            MissingBytes = missingBytes;
            PersistentTotalBytes = persistentTotalBytes;
            PersistentReclaimableBytes = persistentReclaimableBytes;
            PersistentDownloadTempBytes = persistentDownloadTempBytes;
            PersistentReclaimableFileCount = persistentReclaimableFileCount;
            Packages = packages ?? Array.Empty<VFSDiskPackageItem>();
        }
    }

    public readonly struct VFSDownloadBatchSnapshot
    {
        public int BatchId { get; }
        public VFSStatus Status { get; }
        public bool IsPaused { get; }
        public int CompletedCount { get; }
        public int TotalCount { get; }
        public ulong DownloadedBytes { get; }
        public ulong TotalBytes { get; }
        public float Progress { get; }
        public double SpeedBytesPerSecond { get; }

        public VFSDownloadBatchSnapshot(
            int batchId,
            VFSStatus status,
            bool isPaused,
            int completedCount,
            int totalCount,
            ulong downloadedBytes,
            ulong totalBytes,
            float progress,
            double speedBytesPerSecond)
        {
            BatchId = batchId;
            Status = status;
            IsPaused = isPaused;
            CompletedCount = completedCount;
            TotalCount = totalCount;
            DownloadedBytes = downloadedBytes;
            TotalBytes = totalBytes;
            Progress = progress;
            SpeedBytesPerSecond = speedBytesPerSecond;
        }
    }

    public readonly struct VFSDownloadPackageSnapshot
    {
        public string PackageName { get; }
        public string FileName { get; }
        public ulong DownloadedBytes { get; }
        public ulong TotalBytes { get; }
        public float Progress { get; }
        public int ConsumerCount { get; }
        public bool IsCanceling { get; }
        public bool SupportsRangeResume { get; }

        public VFSDownloadPackageSnapshot(
            string packageName,
            string fileName,
            ulong downloadedBytes,
            ulong totalBytes,
            float progress,
            int consumerCount,
            bool isCanceling,
            bool supportsRangeResume)
        {
            PackageName = packageName ?? string.Empty;
            FileName = fileName ?? string.Empty;
            DownloadedBytes = downloadedBytes;
            TotalBytes = totalBytes;
            Progress = progress;
            ConsumerCount = consumerCount;
            IsCanceling = isCanceling;
            SupportsRangeResume = supportsRangeResume;
        }
    }

    public sealed class VFSDownloadStateSnapshot
    {
        public static readonly VFSDownloadStateSnapshot Empty = new VFSDownloadStateSnapshot(
            canDownload: false,
            supportsRangeResume: false,
            totalSpeedBytesPerSecond: 0d,
            batches: Array.Empty<VFSDownloadBatchSnapshot>(),
            inFlightPackages: Array.Empty<VFSDownloadPackageSnapshot>());

        public bool CanDownload { get; }
        public bool SupportsRangeResume { get; }
        public int ActiveBatchCount => Batches.Count;
        public int InFlightPackageCount => InFlightPackages.Count;
        public double TotalSpeedBytesPerSecond { get; }
        public IReadOnlyList<VFSDownloadBatchSnapshot> Batches { get; }
        public IReadOnlyList<VFSDownloadPackageSnapshot> InFlightPackages { get; }

        public VFSDownloadStateSnapshot(
            bool canDownload,
            bool supportsRangeResume,
            double totalSpeedBytesPerSecond,
            IReadOnlyList<VFSDownloadBatchSnapshot> batches,
            IReadOnlyList<VFSDownloadPackageSnapshot> inFlightPackages)
        {
            CanDownload = canDownload;
            SupportsRangeResume = supportsRangeResume;
            TotalSpeedBytesPerSecond = totalSpeedBytesPerSecond;
            Batches = batches ?? Array.Empty<VFSDownloadBatchSnapshot>();
            InFlightPackages = inFlightPackages ?? Array.Empty<VFSDownloadPackageSnapshot>();
        }
    }

    public readonly struct VFSDiagnosticEvent
    {
        public long SequenceId { get; }
        public float RealtimeSeconds { get; }
        public string TimestampLocal { get; }
        public VFSDiagnosticEventLevel Level { get; }
        public string Category { get; }
        public string Message { get; }

        public VFSDiagnosticEvent(
            long sequenceId,
            float realtimeSeconds,
            string timestampLocal,
            VFSDiagnosticEventLevel level,
            string category,
            string message)
        {
            SequenceId = sequenceId;
            RealtimeSeconds = realtimeSeconds;
            TimestampLocal = timestampLocal ?? string.Empty;
            Level = level;
            Category = category ?? string.Empty;
            Message = message ?? string.Empty;
        }
    }

    public sealed class VFSRuntimeSnapshot
    {
        public bool IsInitialized { get; }
        public string BackendName { get; }
        public VFSPlayMode PlayMode { get; }
        public string AppVersion { get; }
        public string ManifestVersion { get; }
        public bool IsFallbackOffline { get; }
        public float IdleUnloadDelaySeconds { get; }
        public bool IsDiagnosticsActive { get; }
        public bool HasBaseline { get; }
        public IReadOnlyList<VFSPackageSnapshot> Packages { get; }
        public IReadOnlyList<VFSAssetSnapshot> Assets { get; }
        public IReadOnlyList<VFSSceneSnapshot> Scenes { get; }
        public IReadOnlyList<VFSHandleSnapshot> Handles { get; }
        public VFSDownloadStateSnapshot Downloads { get; }
        public VFSDiskCoverageSnapshot DiskCoverage { get; }
        public IReadOnlyList<VFSDiagnosticEvent> RecentEvents { get; }

        public VFSRuntimeSnapshot(
            bool isInitialized,
            string backendName,
            VFSPlayMode playMode,
            string manifestVersion,
            IReadOnlyList<VFSPackageSnapshot> packages,
            IReadOnlyList<VFSAssetSnapshot> assets,
            IReadOnlyList<VFSSceneSnapshot> scenes)
            : this(
                isInitialized,
                backendName,
                playMode,
                VFSPaths.CurrentAppVersion,
                manifestVersion,
                isFallbackOffline: false,
                idleUnloadDelaySeconds: 0f,
                isDiagnosticsActive: false,
                hasBaseline: false,
                packages: packages,
                assets: assets,
                scenes: scenes,
                handles: Array.Empty<VFSHandleSnapshot>(),
                downloads: VFSDownloadStateSnapshot.Empty,
                diskCoverage: VFSDiskCoverageSnapshot.Empty,
                recentEvents: Array.Empty<VFSDiagnosticEvent>())
        {
        }

        public VFSRuntimeSnapshot(
            bool isInitialized,
            string backendName,
            VFSPlayMode playMode,
            string appVersion,
            string manifestVersion,
            bool isFallbackOffline,
            float idleUnloadDelaySeconds,
            bool isDiagnosticsActive,
            bool hasBaseline,
            IReadOnlyList<VFSPackageSnapshot> packages,
            IReadOnlyList<VFSAssetSnapshot> assets,
            IReadOnlyList<VFSSceneSnapshot> scenes,
            IReadOnlyList<VFSHandleSnapshot> handles,
            VFSDownloadStateSnapshot downloads,
            VFSDiskCoverageSnapshot diskCoverage,
            IReadOnlyList<VFSDiagnosticEvent> recentEvents)
        {
            IsInitialized = isInitialized;
            BackendName = backendName ?? string.Empty;
            PlayMode = playMode;
            AppVersion = appVersion ?? string.Empty;
            ManifestVersion = manifestVersion ?? string.Empty;
            IsFallbackOffline = isFallbackOffline;
            IdleUnloadDelaySeconds = idleUnloadDelaySeconds;
            IsDiagnosticsActive = isDiagnosticsActive;
            HasBaseline = hasBaseline;
            Packages = packages ?? Array.Empty<VFSPackageSnapshot>();
            Assets = assets ?? Array.Empty<VFSAssetSnapshot>();
            Scenes = scenes ?? Array.Empty<VFSSceneSnapshot>();
            Handles = handles ?? Array.Empty<VFSHandleSnapshot>();
            Downloads = downloads ?? VFSDownloadStateSnapshot.Empty;
            DiskCoverage = diskCoverage ?? VFSDiskCoverageSnapshot.Empty;
            RecentEvents = recentEvents ?? Array.Empty<VFSDiagnosticEvent>();
        }
    }
}
