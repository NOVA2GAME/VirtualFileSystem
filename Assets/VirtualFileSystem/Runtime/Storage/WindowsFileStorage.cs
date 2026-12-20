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
        private readonly object verifiedLock = new object();
        private readonly Dictionary<string, ulong> verifiedPersistentFiles =
            new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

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

            bool ok = TryReadManifestPair(
                VFSPaths.GetPersistentManifestBinaryPath(activeVersion),
                VFSPaths.GetPersistentManifestHashPath(activeVersion),
                out bytes,
                out hash);
            if (!ok)
                Debug.LogWarning($"[VFS] 持久化 version.txt 指向的版本 '{activeVersion}' 缺少有效清单或校验失败。");
            return ok;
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

        public void WritePersistentManifest(string resVersion, byte[] bytes, string hash)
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

        public bool VerifyLocalPackageSync(VFSPackageInfo package, string filePath, bool isPersistent)
        {
            if (package == null || string.IsNullOrEmpty(filePath) || !FileExistsWithExpectedSize(filePath, package.Size))
                return false;

            if (!isPersistent)
                return true;

            if (IsCachedVerified(package.FileName, package.Size))
                return true;

            string actualMd5 = VFSUtility.ComputeFileMd5Hex(filePath);
            if (!string.Equals(actualMd5, package.Hash, StringComparison.OrdinalIgnoreCase))
            {
                Debug.LogWarning($"[VFS] 持久化包 MD5 校验失败: {package.FileName}（期望 {package.Hash}，实际 {actualMd5}）");
                return false;
            }

            MarkVerified(package.FileName, package.Size);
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

            if (IsCachedVerified(package.FileName, package.Size))
                return true;

            string actualMd5 = await VFSUtility.ComputeFileMd5HexAsync(filePath, ct);
            if (!string.Equals(actualMd5, package.Hash, StringComparison.OrdinalIgnoreCase))
            {
                Debug.LogWarning($"[VFS] 持久化包 MD5 校验失败: {package.FileName}（期望 {package.Hash}，实际 {actualMd5}）");
                return false;
            }

            MarkVerified(package.FileName, package.Size);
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
            MarkVerified(package.FileName, package.Size);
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
                    if (!string.Equals(folderVer, activeManifest.Version, StringComparison.OrdinalIgnoreCase))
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
                    SafeDeleteFile(tempFiles[i]);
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

        private bool IsCachedVerified(string fileName, ulong size)
        {
            lock (verifiedLock)
            {
                return verifiedPersistentFiles.TryGetValue(fileName, out ulong cachedSize) && cachedSize == size;
            }
        }

        private void MarkVerified(string fileName, ulong size)
        {
            lock (verifiedLock)
            {
                verifiedPersistentFiles[fileName] = size;
                SaveVerifiedCacheUnlocked();
            }
        }

        private void LoadVerifiedCache()
        {
            lock (verifiedLock)
            {
                verifiedPersistentFiles.Clear();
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
                        int sep = line.IndexOf('|');
                        if (sep <= 0 || sep >= line.Length - 1)
                            continue;
                        string name = line.Substring(0, sep);
                        if (ulong.TryParse(line.Substring(sep + 1), out ulong size))
                            verifiedPersistentFiles[name] = size;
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
                    return;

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
                var sb = new StringBuilder(verifiedPersistentFiles.Count * 64);
                foreach (KeyValuePair<string, ulong> kvp in verifiedPersistentFiles)
                {
                    sb.Append(kvp.Key).Append('|').Append(kvp.Value).Append('\n');
                }
                File.WriteAllText(VFSPaths.PersistentVerifiedCachePath, sb.ToString(), Encoding.UTF8);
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
                        catch (IOException) when (attempt == maxAttempts)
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
