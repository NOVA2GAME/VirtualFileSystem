using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    public readonly struct VFSManifestReadResult
    {
        public bool Success { get; }
        public byte[] Bytes { get; }
        public string Hash { get; }

        public VFSManifestReadResult(bool success, byte[] bytes, string hash)
        {
            Success = success;
            Bytes = bytes;
            Hash = hash;
        }
    }

    /// <summary>
    /// 本地存储与校验抽象接口（Windows 为默认实现，未来扩展 Android/iOS/WebGL 仅需替换此实现）。
    /// </summary>
    public interface IFileStorage
    {
        bool TryReadPersistentManifest(out byte[] bytes, out string hash);

        /// <summary>
        /// 按指定资源版本号直接读取持久化目录中的归档清单（不依赖 version.txt 当前激活指针）。
        /// </summary>
        bool TryReadPersistentManifest(string resVersion, out byte[] bytes, out string hash);

        /// <summary>
        /// 异步读取随包清单（预留异步接口以零成本兼容 Android APK / WebGL 的 UnityWebRequest 读取）。
        /// </summary>
        UniTask<VFSManifestReadResult> ReadBuildInManifestAsync(CancellationToken ct = default);

        void WritePersistentManifest(string resVersion, byte[] bytes, string hash);

        /// <summary>
        /// 写入持久化目录归档清单，并按需决定是否原子推进 version.txt 离线激活指针。
        /// Online 模式仅缓存清单而不覆写 version.txt，避免破坏离线可运行的完整旧版本指针。
        /// </summary>
        void WritePersistentManifest(string resVersion, byte[] bytes, string hash, bool updateVersionPointer);
        void DeletePersistentManifest();

        /// <summary>
        /// 按“持久化目录优先 -> 随包目录兜底”查找文件大小匹配的本地包路径。
        /// </summary>
        bool TryResolveLocalPackage(VFSPackageInfo package, out string filePath, out bool isPersistent);

        /// <summary>
        /// 快速检查本地包是否已通过内容校验（随包副本默认信任；持久化副本须匹配大小与修改时间并命中本地校验缓存）。
        /// </summary>
        bool IsLocalPackageVerifiedFast(VFSPackageInfo package, out string filePath, out bool isPersistent);

        /// <summary>
        /// 使指定持久化包的校验缓存失效，并按需删除已确认损坏的持久化副本。
        /// </summary>
        void InvalidateVerifiedPackage(VFSPackageInfo package, bool deleteCorruptedPersistentFile = false);

        /// <summary>
        /// 将内存中的已校验包缓存索引原子刷新到磁盘。
        /// </summary>
        void FlushVerifiedCache();

        /// <summary>
        /// 检查清单内所有资源包是否都已在本地（持久化或随包）齐全且大小匹配。
        /// </summary>
        bool AreAllPackagesLocallyPresent(VFSManifest manifest, out string missingDetail);

        /// <summary>
        /// 同步校验包文件（持久化文件首次使用自动做 MD5 强校验并记入本地状态）。
        /// </summary>
        bool VerifyLocalPackageSync(VFSPackageInfo package, string filePath, bool isPersistent);

        /// <summary>
        /// 异步校验包文件（线程池计算 MD5，不阻塞主线程）。
        /// </summary>
        UniTask<bool> VerifyLocalPackageAsync(VFSPackageInfo package, string filePath, bool isPersistent, CancellationToken ct = default);

        /// <summary>
        /// 校验临时下载文件（大小 + MD5），通过后原子发布到持久化缓存目录。
        /// </summary>
        UniTask<string> CommitDownloadedPackageAsync(VFSPackageInfo package, string tempFilePath, CancellationToken ct = default);

        string GetTempDownloadPath(VFSPackageInfo package);

        /// <summary>
        /// 清理持久化目录中不在当前生效清单内的废弃包与残留临时文件（跳过正在被句柄持有的包）。
        /// </summary>
        void CleanUnusedPersistentFiles(VFSManifest activeManifest, System.Collections.Generic.HashSet<string> protectedPackageFileNames = null);

        /// <summary>
        /// 统计持久化缓存目录（AssetFiles）当前占用的磁盘总字节数。
        /// </summary>
        ulong GetPersistentCacheSizeBytes();

        /// <summary>
        /// 在后台线程异步统计当前清单的本地磁盘覆盖率（随包 / 持久化 / 缺失）及持久化缓存可清理空间。
        /// </summary>
        UniTask<VFSDiskCoverageSnapshot> ComputeDiskCoverageAsync(
            VFSManifest manifest,
            IReadOnlyCollection<string> loadedPackageNames = null,
            CancellationToken ct = default);

        /// <summary>
        /// 清理持久化缓存目录中未被当前句柄持有的全部缓存包、临时下载文件及清单。
        /// </summary>
        void ClearAllPersistentCache(System.Collections.Generic.HashSet<string> protectedPackageFileNames = null);
    }
}
