using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// Windows 本地文件存储与校验实现。
    /// 支持持久化目录 AssetFiles 优先、随包目录 StreamingAssets 兜底；
    /// 自动识别并校验用户离线拷贝进入 AssetFiles 的新包文件。
    /// </summary>
    public sealed class WindowsFileStorage : IFileStorage
    {
        private readonly struct VerifiedEntry
        {
            public readonly ulong Size;
            public readonly long LastWriteTimeUtcTicks;

            public VerifiedEntry(ulong size, long lastWriteTimeUtcTicks)
            {
                Size = size;
                LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
            }
        }

        private const int VerifiedFlushBatchThreshold = 8;
        private static readonly long VerifiedFlushIntervalTicks = TimeSpan.FromMilliseconds(250).Ticks;

        private readonly object verifiedLock = new object();
        private readonly Dictionary<string, VerifiedEntry> verifiedPersistentFiles =
            new Dictionary<string, VerifiedEntry>(StringComparer.OrdinalIgnoreCase);
        private bool verifiedCacheDirty;
        private int verifiedDirtyCount;
        private long lastVerifiedFlushUtcTicks;

        public WindowsFileStorage()
        {
            LoadVerifiedCache();
        }

        public bool TryReadPersistentManifest(out byte[] bytes, out string hash)
        {
            bytes = null;
            hash = null;

            if (!TryReadVersionPointer(VFSPaths.PersistentVersionFilePath, out string activeVersion, out bool fileExisted))
            {
                if (fileExisted)
                    Debug.LogWarning($"[VFS] 持久化目录 version.txt 内容无效: {VFSPaths.PersistentVersionFilePath}");
                return false;
            }

            bool ok = TryReadPersistentManifest(activeVersion, out bytes, out hash);
            if (!ok)
                Debug.LogWarning($"[VFS] 持久化 version.txt 指向的版本 '{activeVersion}' 缺少有效清单或校验失败。");
            return ok;
        }

        public bool TryReadPersistentManifest(string resVersion, out byte[] bytes, out string hash)
        {
            bytes = null;
            hash = null;

            if (!VFSVersion.TryParse(resVersion, out VFSVersion parsed))
                return false;

            return TryReadManifestPair(
                VFSPaths.GetPersistentManifestBinaryPath(parsed.Value),
                VFSPaths.GetPersistentManifestHashPath(parsed.Value),
                out bytes,
                out hash);
        }

        public UniTask<VFSManifestReadResult> ReadBuildInManifestAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadVersionPointer(VFSPaths.BuildInVersionFilePath, out string activeVersion, out _))
                return UniTask.FromResult(new VFSManifestReadResult(false, null, null));

            bool ok = TryReadManifestPair(
                VFSPaths.GetBuildInManifestBinaryPath(activeVersion),
                VFSPaths.GetBuildInManifestHashPath(activeVersion),
                out byte[] bytes,
                out string hash);
            return UniTask.FromResult(new VFSManifestReadResult(ok, bytes, hash));
        }

        public void WritePersistentManifest(string resVersion, byte[] bytes, string hash) =>
            WritePersistentManifest(resVersion, bytes, hash, updateVersionPointer: true);

        public void WritePersistentManifest(string resVersion, byte[] bytes, string hash, bool updateVersionPointer)
        {
            if (!VFSVersion.TryParse(resVersion, out VFSVersion parsedVer))
                throw new ArgumentException($"清单版本号无效: '{resVersion}'", nameof(resVersion));
            if (bytes == null || bytes.Length == 0)
                throw new ArgumentException("清单数据不能为空。", nameof(bytes));
            if (!VFSUtility.IsValidMd5Hex(hash))
                throw new ArgumentException($"清单哈希无效: {hash}", nameof(hash));

            string ver = parsedVer.Value;
            string verDir = VFSPaths.GetPersistentManifestDirectory(ver);
            Directory.CreateDirectory(verDir);

            string binPath = VFSPaths.GetPersistentManifestBinaryPath(ver);
            string hashPath = VFSPaths.GetPersistentManifestHashPath(ver);
            string tempBin = binPath + VFSPaths.AtomicWriteTempExtension;
            string tempHash = hashPath + VFSPaths.AtomicWriteTempExtension;

            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllText(tempHash, hash.Trim().ToLowerInvariant(), new UTF8Encoding(false));

            ReplaceFile(tempBin, binPath);
            ReplaceFile(tempHash, hashPath);

            if (!updateVersionPointer)
                return;

            // 最后一步原子切换 version.txt 指针：旧版本 Manifest/<oldVer>/ 完整保留
            Directory.CreateDirectory(VFSPaths.PersistentRootDirectory);
            string tempVer = VFSPaths.PersistentVersionFilePath + VFSPaths.AtomicWriteTempExtension;
            File.WriteAllText(tempVer, ver, new UTF8Encoding(false));
            ReplaceFile(tempVer, VFSPaths.PersistentVersionFilePath);
        }

        public void DeletePersistentManifest()
        {
            SafeDeleteFile(VFSPaths.PersistentVersionFilePath);
            if (!Directory.Exists(VFSPaths.PersistentManifestDirectory))
                return;

            try
            {
                string[] subDirs = Directory.GetDirectories(VFSPaths.PersistentManifestDirectory);
                for (int i = 0; i < subDirs.Length; i++)
                    SafeDeleteDirectory(subDirs[i]);
            }
            catch
            {
            }
        }

        public bool TryResolveLocalPackage(VFSPackageInfo package, out string filePath, out bool isPersistent)
        {
            if (package == null)
            {
                filePath = null;
                isPersistent = false;
                return false;
            }

            string persistentPath = VFSPaths.GetPersistentPackagePath(package.FileName);
            if (FileExistsWithExpectedSize(persistentPath, package.Size))
            {
                filePath = persistentPath;
                isPersistent = true;
                return true;
            }

            string buildInPath = VFSPaths.GetBuildInPackagePath(package.FileName);
            if (FileExistsWithExpectedSize(buildInPath, package.Size))
            {
                filePath = buildInPath;
                isPersistent = false;
                return true;
            }

            filePath = null;
            isPersistent = false;
            return false;
        }

        public bool AreAllPackagesLocallyPresent(VFSManifest manifest, out string missingDetail)
        {
            if (manifest == null)
            {
                missingDetail = "清单为空。";
                return false;
            }

            for (int i = 0; i < manifest.Packages.Count; i++)
            {
                VFSPackageInfo pkg = manifest.Packages[i];
                if (!TryResolveLocalPackage(pkg, out _, out _))
                {
                    missingDetail = $"缺少或大小不匹配的资源包: {pkg.FileName}（期望 {pkg.Size} 字节）";
                    return false;
                }
            }

            missingDetail = null;
            return true;
        }

        public bool IsLocalPackageVerifiedFast(VFSPackageInfo package, out string filePath, out bool isPersistent)
        {
            if (!TryResolveLocalPackage(package, out filePath, out isPersistent))
                return false;

            if (!isPersistent)
                return true;

            return IsCachedVerified(package.FileName, filePath, package.Size);
        }

        public void InvalidateVerifiedPackage(VFSPackageInfo package, bool deleteCorruptedPersistentFile = false)
        {
            if (package == null || string.IsNullOrEmpty(package.FileName))
                return;

            lock (verifiedLock)
            {
                if (verifiedPersistentFiles.Remove(package.FileName))
                {
                    verifiedCacheDirty = true;
                    SaveVerifiedCacheUnlocked();
                }
            }

            if (deleteCorruptedPersistentFile)
                SafeDeleteFile(VFSPaths.GetPersistentPackagePath(package.FileName));
        }

        public void FlushVerifiedCache()
        {
            lock (verifiedLock)
            {
                if (verifiedCacheDirty)
                    SaveVerifiedCacheUnlocked();
            }
        }

        public bool VerifyLocalPackageSync(VFSPackageInfo package, string filePath, bool isPersistent)
        {
            if (package == null || string.IsNullOrEmpty(filePath) || !FileExistsWithExpectedSize(filePath, package.Size))
                return false;

            if (!isPersistent)
                return true;

            if (IsCachedVerified(package.FileName, filePath, package.Size))
                return true;

            string actualMd5 = VFSUtility.ComputeFileMd5Hex(filePath);
            if (!string.Equals(actualMd5, package.Hash, StringComparison.OrdinalIgnoreCase))
            {
                Debug.LogWarning($"[VFS] 持久化包 MD5 校验失败: {package.FileName}（期望 {package.Hash}，实际 {actualMd5}）");
                InvalidateVerifiedPackage(package, deleteCorruptedPersistentFile: false);
                return false;
            }

            MarkVerified(package.FileName, filePath, package.Size);
            return true;
        }

        public async UniTask<bool> VerifyLocalPackageAsync(
            VFSPackageInfo package,
            string filePath,
            bool isPersistent,
            CancellationToken ct = default)
        {
            if (package == null || string.IsNullOrEmpty(filePath) || !FileExistsWithExpectedSize(filePath, package.Size))
                return false;

            if (!isPersistent)
                return true;

            if (IsCachedVerified(package.FileName, filePath, package.Size))
                return true;

            string actualMd5 = await VFSUtility.ComputeFileMd5HexAsync(filePath, ct);
            if (!string.Equals(actualMd5, package.Hash, StringComparison.OrdinalIgnoreCase))
            {
                Debug.LogWarning($"[VFS] 持久化包 MD5 校验失败: {package.FileName}（期望 {package.Hash}，实际 {actualMd5}）");
                InvalidateVerifiedPackage(package, deleteCorruptedPersistentFile: false);
                return false;
            }

            MarkVerified(package.FileName, filePath, package.Size);
            return true;
        }

        public async UniTask<string> CommitDownloadedPackageAsync(
            VFSPackageInfo package,
            string tempFilePath,
            CancellationToken ct = default)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (string.IsNullOrEmpty(tempFilePath) || !File.Exists(tempFilePath))
                throw new FileNotFoundException($"临时下载文件不存在: {tempFilePath}");

            ulong actualSize = (ulong)new FileInfo(tempFilePath).Length;
            if (actualSize != package.Size)
            {
                SafeDeleteFile(tempFilePath);
                throw new InvalidDataException($"下载文件大小校验失败: {package.FileName}（期望 {package.Size}，实际 {actualSize}）");
            }

            string actualMd5 = await VFSUtility.ComputeFileMd5HexAsync(tempFilePath, ct);
            if (!string.Equals(actualMd5, package.Hash, StringComparison.OrdinalIgnoreCase))
            {
                SafeDeleteFile(tempFilePath);
                throw new InvalidDataException($"下载文件 MD5 校验失败: {package.FileName}（期望 {package.Hash}，实际 {actualMd5}）");
            }

            Directory.CreateDirectory(VFSPaths.PersistentPackagesDirectory);
            string finalPath = VFSPaths.GetPersistentPackagePath(package.FileName);
            ReplaceFile(tempFilePath, finalPath);
            MarkVerified(package.FileName, finalPath, package.Size);
            return finalPath;
        }

        public string GetTempDownloadPath(VFSPackageInfo package)
        {
            Directory.CreateDirectory(VFSPaths.PersistentDownloadsDirectory);
            return VFSPaths.GetTempDownloadPath(package.FileName);
        }

        public void CleanUnusedPersistentFiles(VFSManifest activeManifest, HashSet<string> protectedPackageFileNames = null)
        {
            if (activeManifest == null)
                return;

            var validFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < activeManifest.Packages.Count; i++)
                validFileNames.Add(activeManifest.Packages[i].FileName);

            var preservedVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                activeManifest.Version
            };

            // 检查持久化离线指针 version.txt：
            // - 若对应离线清单与当前 activeManifest 属于同一 AppVersion，则一并保留其清单目录与引用 .pkg；
            // - 若对应离线清单属于已失效的旧 AppVersion（即使 ResVersion 碰巧同名），不予保留并清除悬空 version.txt；
            // - 若 version.txt 无效或对应持久化清单不可读，采用 Fail-Closed 策略中止清理防止误删。
            if (TryReadVersionPointer(VFSPaths.PersistentVersionFilePath, out string offlineVersion, out bool versionFileExisted))
            {
                bool sameResVersion = string.Equals(offlineVersion, activeManifest.Version, StringComparison.OrdinalIgnoreCase);
                string offlineDir = VFSPaths.GetPersistentManifestDirectory(offlineVersion);
                if (!sameResVersion || Directory.Exists(offlineDir))
                {
                    if (!TryReadPersistentManifest(offlineVersion, out byte[] offlineBytes, out _))
                    {
                        Debug.LogWarning(
                            $"[VFS] 离线 version.txt 指向的版本 '{offlineVersion}' 清单缺失或不可读，已中止本次持久化缓存清理以防误删离线版本资源。");
                        return;
                    }

                    VFSManifest offlineManifest;
                    try
                    {
                        offlineManifest = VFSManifest.FromBinary(offlineBytes);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning(
                            $"[VFS] 离线 version.txt 指向的版本 '{offlineVersion}' 清单解析失败（{ex.Message}），已中止本次持久化缓存清理以防误删离线版本资源。");
                        return;
                    }

                    if (string.Equals(offlineManifest.AppVersion, activeManifest.AppVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        preservedVersions.Add(offlineVersion);
                        if (!string.IsNullOrEmpty(offlineManifest.Version))
                            preservedVersions.Add(offlineManifest.Version);
                        for (int i = 0; i < offlineManifest.Packages.Count; i++)
                            validFileNames.Add(offlineManifest.Packages[i].FileName);
                    }
                    else
                    {
                        // 离线指针属于已失效的旧 AppVersion 大版本（含同 ResVersion 场景）：不保留旧清单与旧包，并清除悬空 version.txt
                        preservedVersions.Remove(offlineVersion);
                        SafeDeleteFile(VFSPaths.PersistentVersionFilePath);
                    }
                }
            }
            else if (versionFileExisted)
            {
                Debug.LogWarning(
                    $"[VFS] 持久化目录 version.txt 无法读取或格式无效（{VFSPaths.PersistentVersionFilePath}），已中止本次持久化缓存清理以防误删离线版本资源。");
                return;
            }

            if (Directory.Exists(VFSPaths.PersistentPackagesDirectory))
            {
                string[] files = Directory.GetFiles(VFSPaths.PersistentPackagesDirectory);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (protectedPackageFileNames != null && protectedPackageFileNames.Contains(name))
                        continue;
                    if (!validFileNames.Contains(name))
                        SafeDeleteFile(files[i]);
                }
            }

            if (Directory.Exists(VFSPaths.PersistentDownloadsDirectory))
            {
                string[] tempFiles = Directory.GetFiles(VFSPaths.PersistentDownloadsDirectory, "*" + VFSPaths.DownloadTempExtension);
                for (int i = 0; i < tempFiles.Length; i++)
                {
                    string fileName = Path.GetFileName(tempFiles[i]);
                    string pkgFileName = fileName.EndsWith(VFSPaths.DownloadTempExtension, StringComparison.OrdinalIgnoreCase)
                        ? fileName.Substring(0, fileName.Length - VFSPaths.DownloadTempExtension.Length)
                        : fileName;
                    if (protectedPackageFileNames != null && protectedPackageFileNames.Contains(pkgFileName))
                        continue;
                    if (!validFileNames.Contains(pkgFileName))
                        SafeDeleteFile(tempFiles[i]);
                }
            }

            if (Directory.Exists(VFSPaths.PersistentManifestDirectory))
            {
                string[] verDirs = Directory.GetDirectories(VFSPaths.PersistentManifestDirectory);
                for (int i = 0; i < verDirs.Length; i++)
                {
                    string folderVer = Path.GetFileName(verDirs[i]);
                    if (!preservedVersions.Contains(folderVer))
                        SafeDeleteDirectory(verDirs[i]);
                }
            }

            PruneVerifiedCache(validFileNames);
        }

        public ulong GetPersistentCacheSizeBytes()
        {
            string root = VFSPaths.PersistentRootDirectory;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return 0UL;

            ulong total = 0UL;
            try
            {
                string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        total += (ulong)new FileInfo(files[i]).Length;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            return total;
        }

        public UniTask<VFSDiskCoverageSnapshot> ComputeDiskCoverageAsync(
            VFSManifest manifest,
            IReadOnlyCollection<string> loadedPackageNames = null,
            CancellationToken ct = default)
        {
            if (manifest == null)
                return UniTask.FromResult(VFSDiskCoverageSnapshot.Empty);

            // 在主线程提前解析 VFSPaths 目录（避免后台线程访问 Application.dataPath / streamingAssetsPath）
            string buildInPackagesDir = VFSPaths.BuildInPackagesDirectory;
            string persistentRootDir = VFSPaths.PersistentRootDirectory;
            string persistentPackagesDir = VFSPaths.PersistentPackagesDirectory;
            string persistentDownloadsDir = VFSPaths.PersistentDownloadsDirectory;
            string persistentManifestDir = VFSPaths.PersistentManifestDirectory;
            string persistentVersionPath = VFSPaths.PersistentVersionFilePath;

            HashSet<string> loadedSet = loadedPackageNames != null && loadedPackageNames.Count > 0
                ? new HashSet<string>(loadedPackageNames, StringComparer.OrdinalIgnoreCase)
                : null;

            return UniTask.RunOnThreadPool(() => ComputeDiskCoverageCore(
                manifest,
                loadedSet,
                buildInPackagesDir,
                persistentRootDir,
                persistentPackagesDir,
                persistentDownloadsDir,
                persistentManifestDir,
                persistentVersionPath,
                ct), cancellationToken: ct);
        }

        private static VFSDiskCoverageSnapshot ComputeDiskCoverageCore(
            VFSManifest manifest,
            HashSet<string> loadedSet,
            string buildInPackagesDir,
            string persistentRootDir,
            string persistentPackagesDir,
            string persistentDownloadsDir,
            string persistentManifestDir,
            string persistentVersionPath,
            CancellationToken ct)
        {
            int totalPkgs = manifest.Packages.Count;
            ulong totalBytes = 0UL;
            int buildInPkgs = 0;
            ulong buildInBytes = 0UL;
            int persistentPkgs = 0;
            ulong persistentBytes = 0UL;
            int missingPkgs = 0;
            ulong missingBytes = 0UL;

            var items = new List<VFSDiskPackageItem>(totalPkgs);
            var preservedPkgFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preservedManifestVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                manifest.Version
            };

            for (int i = 0; i < totalPkgs; i++)
            {
                ct.ThrowIfCancellationRequested();
                VFSPackageInfo pkg = manifest.Packages[i];
                totalBytes += pkg.Size;
                preservedPkgFiles.Add(pkg.FileName);

                string persistentFile = Path.Combine(persistentPackagesDir, pkg.FileName);
                string buildInFile = Path.Combine(buildInPackagesDir, pkg.FileName);

                VFSPackageDiskLocation loc;
                if (FileExistsWithExpectedSize(persistentFile, pkg.Size))
                {
                    loc = VFSPackageDiskLocation.Persistent;
                    persistentPkgs++;
                    persistentBytes += pkg.Size;
                }
                else if (FileExistsWithExpectedSize(buildInFile, pkg.Size))
                {
                    loc = VFSPackageDiskLocation.BuildIn;
                    buildInPkgs++;
                    buildInBytes += pkg.Size;
                }
                else
                {
                    loc = VFSPackageDiskLocation.Missing;
                    missingPkgs++;
                    missingBytes += pkg.Size;
                }

                bool isLoaded = loadedSet != null && loadedSet.Contains(pkg.PackageName);
                items.Add(new VFSDiskPackageItem(
                    pkg.PackageName,
                    pkg.FileName,
                    pkg.PackageType,
                    pkg.Size,
                    loc,
                    pkg.IsResident,
                    isLoaded));
            }

            // 同步识别离线 version.txt 指向的同 AppVersion 保留集合，使“可清理空间”口径与 ClearUnusedCacheAsync 一致
            if (TryReadVersionPointer(persistentVersionPath, out string offlineVer, out _) &&
                !string.Equals(offlineVer, manifest.Version, StringComparison.OrdinalIgnoreCase))
            {
                string offlineBinPath = Path.Combine(persistentManifestDir, offlineVer, VFSPaths.ManifestBinaryFileName);
                if (File.Exists(offlineBinPath))
                {
                    try
                    {
                        VFSManifest offlineManifest = VFSManifest.FromBinary(File.ReadAllBytes(offlineBinPath));
                        if (string.Equals(offlineManifest.AppVersion, manifest.AppVersion, StringComparison.OrdinalIgnoreCase))
                        {
                            preservedManifestVersions.Add(offlineVer);
                            for (int i = 0; i < offlineManifest.Packages.Count; i++)
                                preservedPkgFiles.Add(offlineManifest.Packages[i].FileName);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            ulong persistentTotalBytes = 0UL;
            ulong persistentDownloadTempBytes = 0UL;
            ulong persistentReclaimableBytes = 0UL;
            int persistentReclaimableFileCount = 0;

            if (!string.IsNullOrEmpty(persistentRootDir) && Directory.Exists(persistentRootDir))
            {
                try
                {
                    string[] allFiles = Directory.GetFiles(persistentRootDir, "*", SearchOption.AllDirectories);
                    string normPackagesDir = NormalizeDirPrefix(persistentPackagesDir);
                    string normDownloadsDir = NormalizeDirPrefix(persistentDownloadsDir);
                    string normManifestDir = NormalizeDirPrefix(persistentManifestDir);

                    for (int i = 0; i < allFiles.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string filePath = allFiles[i];
                        ulong size;
                        try
                        {
                            size = (ulong)new FileInfo(filePath).Length;
                        }
                        catch
                        {
                            continue;
                        }

                        persistentTotalBytes += size;
                        string normFile = filePath.Replace('/', '\\');

                        if (normFile.StartsWith(normDownloadsDir, StringComparison.OrdinalIgnoreCase))
                        {
                            persistentDownloadTempBytes += size;
                            persistentReclaimableBytes += size;
                            persistentReclaimableFileCount++;
                        }
                        else if (normFile.StartsWith(normPackagesDir, StringComparison.OrdinalIgnoreCase))
                        {
                            string fileName = Path.GetFileName(normFile);
                            if (!preservedPkgFiles.Contains(fileName))
                            {
                                persistentReclaimableBytes += size;
                                persistentReclaimableFileCount++;
                            }
                        }
                        else if (normFile.StartsWith(normManifestDir, StringComparison.OrdinalIgnoreCase))
                        {
                            string rel = normFile.Substring(normManifestDir.Length);
                            int slash = rel.IndexOf('\\');
                            if (slash > 0)
                            {
                                string verFolder = rel.Substring(0, slash);
                                if (!preservedManifestVersions.Contains(verFolder))
                                {
                                    persistentReclaimableBytes += size;
                                    persistentReclaimableFileCount++;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }

            return new VFSDiskCoverageSnapshot(
                isComputed: true,
                totalManifestPackages: totalPkgs,
                totalManifestBytes: totalBytes,
                buildInPackages: buildInPkgs,
                buildInBytes: buildInBytes,
                persistentActivePackages: persistentPkgs,
                persistentActiveBytes: persistentBytes,
                missingPackages: missingPkgs,
                missingBytes: missingBytes,
                persistentTotalBytes: persistentTotalBytes,
                persistentReclaimableBytes: persistentReclaimableBytes,
                persistentDownloadTempBytes: persistentDownloadTempBytes,
                persistentReclaimableFileCount: persistentReclaimableFileCount,
                packages: items);
        }

        private static string NormalizeDirPrefix(string dir)
        {
            if (string.IsNullOrEmpty(dir))
                return string.Empty;
            string norm = dir.Replace('/', '\\');
            return norm.EndsWith("\\", StringComparison.Ordinal) ? norm : norm + "\\";
        }

        public void ClearAllPersistentCache(HashSet<string> protectedPackageFileNames = null)
        {
            var remaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(VFSPaths.PersistentPackagesDirectory))
            {
                string[] files = Directory.GetFiles(VFSPaths.PersistentPackagesDirectory);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (protectedPackageFileNames != null && protectedPackageFileNames.Contains(name))
                    {
                        remaining.Add(name);
                        continue;
                    }
                    SafeDeleteFile(files[i]);
                }
            }

            if (Directory.Exists(VFSPaths.PersistentDownloadsDirectory))
            {
                string[] tempFiles = Directory.GetFiles(VFSPaths.PersistentDownloadsDirectory);
                for (int i = 0; i < tempFiles.Length; i++)
                {
                    string fileName = Path.GetFileName(tempFiles[i]);
                    string pkgFileName = fileName.EndsWith(VFSPaths.DownloadTempExtension, StringComparison.OrdinalIgnoreCase)
                        ? fileName.Substring(0, fileName.Length - VFSPaths.DownloadTempExtension.Length)
                        : fileName;
                    if (protectedPackageFileNames != null &&
                        (protectedPackageFileNames.Contains(fileName) || protectedPackageFileNames.Contains(pkgFileName)))
                    {
                        continue;
                    }
                    SafeDeleteFile(tempFiles[i]);
                }
            }

            if (remaining.Count == 0)
                DeletePersistentManifest();

            PruneVerifiedCache(remaining);
        }

        private static bool TryReadVersionPointer(string versionFilePath, out string version, out bool fileExisted)
        {
            version = null;
            fileExisted = false;

            if (string.IsNullOrEmpty(versionFilePath) || !File.Exists(versionFilePath))
                return false;

            fileExisted = true;
            try
            {
                string text = File.ReadAllText(versionFilePath, Encoding.UTF8).Trim().TrimStart('\uFEFF');
                if (!VFSVersion.TryParse(text, out VFSVersion parsed))
                    return false;

                version = parsed.Value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void SafeDeleteDirectory(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }

        private bool TryReadManifestPair(string binPath, string hashPath, out byte[] bytes, out string hash)
        {
            bytes = null;
            hash = null;

            if (!File.Exists(binPath) || !File.Exists(hashPath))
                return false;

            try
            {
                string storedHash = File.ReadAllText(hashPath, Encoding.UTF8).Trim();
                if (!VFSUtility.IsValidMd5Hex(storedHash))
                    return false;

                byte[] data = File.ReadAllBytes(binPath);
                if (data == null || data.Length == 0)
                    return false;

                string actualHash = VFSUtility.ComputeMd5Hex(data);
                if (!string.Equals(actualHash, storedHash, StringComparison.OrdinalIgnoreCase))
                    return false;

                bytes = data;
                hash = storedHash.ToLowerInvariant();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool FileExistsWithExpectedSize(string path, ulong expectedSize)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;

            try
            {
                return (ulong)new FileInfo(path).Length == expectedSize;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetLastWriteTimeUtcTicks(string filePath, out long ticks)
        {
            ticks = 0;
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return false;

            try
            {
                ticks = File.GetLastWriteTimeUtc(filePath).Ticks;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsCachedVerified(string fileName, string filePath, ulong size)
        {
            if (!TryGetLastWriteTimeUtcTicks(filePath, out long lastWriteTicks))
                return false;

            lock (verifiedLock)
            {
                return verifiedPersistentFiles.TryGetValue(fileName, out VerifiedEntry cached) &&
                       cached.Size == size &&
                       cached.LastWriteTimeUtcTicks == lastWriteTicks;
            }
        }

        private void MarkVerified(string fileName, string filePath, ulong size)
        {
            if (!TryGetLastWriteTimeUtcTicks(filePath, out long lastWriteTicks))
                return;

            lock (verifiedLock)
            {
                verifiedPersistentFiles[fileName] = new VerifiedEntry(size, lastWriteTicks);
                verifiedCacheDirty = true;
                verifiedDirtyCount++;

                long nowTicks = DateTime.UtcNow.Ticks;
                if (lastVerifiedFlushUtcTicks == 0 ||
                    verifiedDirtyCount >= VerifiedFlushBatchThreshold ||
                    nowTicks - lastVerifiedFlushUtcTicks >= VerifiedFlushIntervalTicks)
                {
                    SaveVerifiedCacheUnlocked();
                }
            }
        }

        private void LoadVerifiedCache()
        {
            lock (verifiedLock)
            {
                verifiedPersistentFiles.Clear();
                verifiedCacheDirty = false;
                verifiedDirtyCount = 0;
                string path = VFSPaths.PersistentVerifiedCachePath;
                if (!File.Exists(path))
                    return;

                try
                {
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i].Trim();
                        if (string.IsNullOrEmpty(line))
                            continue;
                        // 格式：FileName|Size|LastWriteTimeUtcTicks
                        string[] parts = line.Split('|');
                        if (parts.Length != 3 || string.IsNullOrEmpty(parts[0]))
                            continue;
                        if (ulong.TryParse(parts[1], out ulong size) &&
                            long.TryParse(parts[2], out long lastWriteTicks))
                        {
                            verifiedPersistentFiles[parts[0]] = new VerifiedEntry(size, lastWriteTicks);
                        }
                    }
                }
                catch
                {
                    verifiedPersistentFiles.Clear();
                }
            }
        }

        private void PruneVerifiedCache(HashSet<string> validFileNames)
        {
            lock (verifiedLock)
            {
                var toRemove = new List<string>();
                foreach (string key in verifiedPersistentFiles.Keys)
                {
                    if (!validFileNames.Contains(key))
                        toRemove.Add(key);
                }

                if (toRemove.Count == 0)
                {
                    if (verifiedCacheDirty)
                        SaveVerifiedCacheUnlocked();
                    return;
                }

                for (int i = 0; i < toRemove.Count; i++)
                    verifiedPersistentFiles.Remove(toRemove[i]);

                SaveVerifiedCacheUnlocked();
            }
        }

        private void SaveVerifiedCacheUnlocked()
        {
            try
            {
                Directory.CreateDirectory(VFSPaths.PersistentManifestDirectory);
                var sb = new StringBuilder(verifiedPersistentFiles.Count * 80);
                foreach (KeyValuePair<string, VerifiedEntry> kvp in verifiedPersistentFiles)
                {
                    sb.Append(kvp.Key)
                      .Append('|')
                      .Append(kvp.Value.Size)
                      .Append('|')
                      .Append(kvp.Value.LastWriteTimeUtcTicks)
                      .Append('\n');
                }
                string cachePath = VFSPaths.PersistentVerifiedCachePath;
                string tempPath = cachePath + VFSPaths.AtomicWriteTempExtension;
                File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(false));
                ReplaceFile(tempPath, cachePath);
                verifiedCacheDirty = false;
                verifiedDirtyCount = 0;
                lastVerifiedFlushUtcTicks = DateTime.UtcNow.Ticks;
            }
            catch
            {
                // 缓存索引写失败不影响主链路，下次将自动重新计算 MD5。
            }
        }

        private static void ReplaceFile(string sourcePath, string destinationPath)
        {
            const int maxAttempts = 5;
            int delayMs = 50;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    if (File.Exists(destinationPath))
                    {
                        try
                        {
                            File.Replace(sourcePath, destinationPath, destinationBackupFileName: null);
                            return;
                        }
                        catch (PlatformNotSupportedException)
                        {
                            File.Delete(destinationPath);
                        }
                    }

                    File.Move(sourcePath, destinationPath);
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
                {
                    // Windows 实时杀毒软件可能短暂锁定刚落盘的 .tmp / .download 文件，短间隔退避重试即可避免偶发失败
                    Thread.Sleep(delayMs);
                    delayMs *= 2;
                }
            }
        }

        private static void SafeDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
