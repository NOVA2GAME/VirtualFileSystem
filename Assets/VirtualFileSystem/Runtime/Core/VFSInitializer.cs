using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    internal readonly struct VFSInitResult
    {
        public VFSManifest Manifest { get; }
        public bool IsFallbackOffline { get; }

        public VFSInitResult(VFSManifest manifest, bool isFallbackOffline)
        {
            Manifest = manifest;
            IsFallbackOffline = isFallbackOffline;
        }
    }

    /// <summary>
    /// VFS 初始化器（严格实现三模式边界）：
    /// - Standalone（纯离线）：不联网；优先持久化完整清单（按 version.txt 指针加载），不完整时安全回退随包清单（绝不删除持久化已有文件）。
    /// - WeakOnline（弱联网）：启动尝试一次全量热更（支持进度/暂停/跳过回调），仅当全部新包下载校验通过后才原子切换 version.txt 指向新清单；
    ///   任何失败、断网或跳过均安全回退本地完整旧版，并保留未下完的 .download 断点。进入游戏后运行期 100% 离线态。
    /// - Online（强联网）：强制与远端协商最新清单，失败直接报错绝不回退；运行期支持预下载与边玩边下。
    /// 注：任何模式下初始化均不自动删除持久化目录旧包与旧清单（支持多模式切换与手动改 version.txt 秒回退）；旧缓存由业务按需调用 VirtualFileSystem.ClearUnusedCacheAsync() 主动清理。
    /// </summary>
    internal sealed class VFSInitializer
    {
        private readonly IFileStorage storage;

        public VFSInitializer(IFileStorage storage)
        {
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        }

        public async UniTask<VFSInitResult> InitializeAsync(
            VFSInitOptions options,
            CancellationToken ct = default,
            Action<VFSDownloadManager> onWeakOnlineDownloadManagerChanged = null)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            ct.ThrowIfCancellationRequested();

            if (options.PlayMode == VFSPlayMode.Standalone)
            {
                VFSManifest local = await LoadLocalCompleteManifestAsync(ct);
                return new VFSInitResult(local, isFallbackOffline: false);
            }

            if (options.RemoteFileSource == null)
                throw new ArgumentNullException(nameof(options.RemoteFileSource), "Online 和 WeakOnline 模式必须提供 IRemoteFileSource。");

            if (options.PlayMode == VFSPlayMode.Online)
            {
                (VFSManifest manifest, byte[] bytes, string hash, bool matchedCachedPersistent) =
                    await FetchRemoteManifestInMemoryAsync(options.RemoteFileSource, ct);

                // Online 模式仅缓存 Manifest/<remoteVersion>/ 而不推进 version.txt：
                // version.txt 严格代表“本地完整可离线运行的版本指针”，防止半下载 Online 版本覆盖旧完整离线版本并支持手动改 version.txt 回退。
                if (!matchedCachedPersistent)
                    storage.WritePersistentManifest(manifest.Version, bytes, hash, updateVersionPointer: false);

                return new VFSInitResult(manifest, isFallbackOffline: false);
            }

            // WeakOnline：启动时尝试一次全量热更，全部新包校验通过才原子切换 version.txt 到新清单；否则安全回退本地完整旧版
            try
            {
                (VFSManifest remoteManifest, byte[] remoteBytes, string remoteHash, _) =
                    await FetchRemoteManifestInMemoryAsync(options.RemoteFileSource, ct);

                // 提交前完整性保障：对持久化目录中未命中 verified_packages.txt（或修改时间已变）的本地包做并发异步 MD5 校验，
                // 校验失败立即删除损坏副本使其自动回退随包或进入下方待下载列表，避免损坏包逃逸至离线运行期。
                await VerifyUnverifiedPersistentPackagesAsync(remoteManifest, options.MaxConcurrentDownloads, ct);

                var updateDlMgr = new VFSDownloadManager(
                    storage,
                    options.RemoteFileSource,
                    VFSPlayMode.Online,
                    options.MaxConcurrentDownloads);
                onWeakOnlineDownloadManagerChanged?.Invoke(updateDlMgr);

                try
                {
                    VFSDownloadHandle dl = updateDlMgr.CreateBatchDownload(new List<VFSPackageInfo>(remoteManifest.Packages));
                    if (dl.PendingPackageCount > 0)
                    {
                        VFSDiagnosticsTracker.RecordEvent(
                            VFSDiagnosticEventLevel.Info,
                            "Update",
                            $"WeakOnline 检测到新版本 {remoteManifest.Version}，待下载 {dl.PendingPackageCount} 个包（{VFSUtility.FormatBytes(dl.TotalBytes)}）");
                        using (ct.Register(() => dl.Cancel()))
                        {
                            if (options.OnWeakOnlineUpdateAsync != null)
                            {
                                await options.OnWeakOnlineUpdateAsync(dl);
                                ct.ThrowIfCancellationRequested();
                                if (!dl.IsDone)
                                {
                                    dl.Start();
                                    await dl.ToUniTask(ct);
                                }
                            }
                            else
                            {
                                dl.Start();
                                await dl.ToUniTask(ct);
                            }
                        }

                        ct.ThrowIfCancellationRequested();

                        if (!dl.IsSucceed)
                        {
                            storage.FlushVerifiedCache();
                            VFSDiagnosticsTracker.RecordEvent(
                                VFSDiagnosticEventLevel.Warning,
                                "Update",
                                $"WeakOnline 启动更新未完成（状态={dl.Status}，原因={dl.Error}），已回退本地版本");
                            Debug.LogWarning($"[VFS] WeakOnline 启动更新未完成（状态={dl.Status}，原因={dl.Error}），已安全回退本地完整版本。");
                            VFSManifest fallback = await LoadLocalCompleteManifestAsync(ct);
                            return new VFSInitResult(fallback, isFallbackOffline: true);
                        }
                    }
                }
                finally
                {
                    onWeakOnlineDownloadManagerChanged?.Invoke(null);
                    updateDlMgr.Shutdown();
                }

                storage.FlushVerifiedCache();

                // 最终提交门禁：确认远端清单内每个包都具备合法随包副本或已通过认证的持久化副本，杜绝未修复坏包提交到 version.txt
                for (int i = 0; i < remoteManifest.Packages.Count; i++)
                {
                    VFSPackageInfo pkg = remoteManifest.Packages[i];
                    if (!storage.IsLocalPackageVerifiedFast(pkg, out _, out _))
                    {
                        throw new IOException(
                            $"WeakOnline 提交前完整性门禁未通过：资源包 '{pkg.FileName}' 未处于已验证就绪状态，已中止切换新版本。");
                    }
                }

                // 仅当全部新包本地齐全且校验通过后，才原子写入新清单并切换 version.txt（不自动删除旧包，由业务按需调用 ClearUnusedCacheAsync）
                bool activePointerAlreadyMatches =
                    storage.TryReadPersistentManifest(out _, out string activeHash) &&
                    string.Equals(activeHash, remoteHash, StringComparison.OrdinalIgnoreCase);
                if (!activePointerAlreadyMatches)
                    storage.WritePersistentManifest(remoteManifest.Version, remoteBytes, remoteHash, updateVersionPointer: true);
                return new VFSInitResult(remoteManifest, isFallbackOffline: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                VFSDiagnosticsTracker.RecordEvent(
                    VFSDiagnosticEventLevel.Warning,
                    "Update",
                    $"WeakOnline 启动更新异常，已回退本地版本: {ex.Message}");
                Debug.LogWarning($"[VFS] WeakOnline 启动远端更新失败，已安全回退本地完整版本: {ex.Message}");
                VFSManifest fallback = await LoadLocalCompleteManifestAsync(ct);
                return new VFSInitResult(fallback, isFallbackOffline: true);
            }
        }

        private async UniTask<(VFSManifest manifest, byte[] bytes, string hash, bool matchedLocalPersistent)> FetchRemoteManifestInMemoryAsync(
            IRemoteFileSource remoteSource,
            CancellationToken ct)
        {
            string versionText = await remoteSource.GetRemoteVersionAsync(ct);
            if (!VFSVersion.TryParse(versionText, out VFSVersion remoteVersion))
                throw new InvalidDataException($"远端版本号格式无效: '{versionText}'");

            string remoteHash = (await remoteSource.GetManifestHashAsync(remoteVersion, ct))?.Trim();
            if (!VFSUtility.IsValidMd5Hex(remoteHash))
                throw new InvalidDataException($"远端清单哈希不是有效的 32 位 MD5: '{remoteHash}'");

            // 1. 若持久化目录已归档同版本同 Hash 清单且应用版本匹配，直接复用（按版本号直查，不依赖 version.txt 指针）
            if (storage.TryReadPersistentManifest(remoteVersion.Value, out byte[] pBytes, out string pHash) &&
                string.Equals(pHash, remoteHash, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    VFSManifest persistent = VFSManifest.FromBinary(pBytes);
                    EnsureAppVersionMatches(persistent, "持久化清单");
                    return (persistent, pBytes, remoteHash, true);
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch
                {
                }
            }

            // 2. 若随包目录已有同 Hash 清单且应用版本匹配，复用字节（免下载）
            VFSManifestReadResult buildIn = await storage.ReadBuildInManifestAsync(ct);
            if (buildIn.Success && string.Equals(buildIn.Hash, remoteHash, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    VFSManifest buildInManifest = VFSManifest.FromBinary(buildIn.Bytes);
                    EnsureAppVersionMatches(buildInManifest, "随包清单");
                    return (buildInManifest, buildIn.Bytes, remoteHash, false);
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch
                {
                }
            }

            // 3. 下载远端二进制清单并校验 MD5、结构完整性与应用版本 AppVersion（暂存于内存，不提前落盘覆盖旧清单）
            byte[] manifestBytes = await remoteSource.DownloadManifestAsync(remoteVersion, ct);
            if (manifestBytes == null || manifestBytes.Length == 0)
                throw new InvalidDataException("下载的远端清单数据为空。");

            string actualHash = VFSUtility.ComputeMd5Hex(manifestBytes);
            if (!string.Equals(actualHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"远端清单 MD5 不匹配（期望 {remoteHash}，实际 {actualHash}）。");

            VFSManifest parsed = VFSManifest.FromBinary(manifestBytes);
            EnsureAppVersionMatches(parsed, "远端清单");
            return (parsed, manifestBytes, remoteHash, false);
        }

        private async UniTask VerifyUnverifiedPersistentPackagesAsync(
            VFSManifest manifest,
            int maxConcurrency,
            CancellationToken ct)
        {
            if (manifest == null || manifest.Packages.Count == 0)
                return;

            var unverified = new List<(VFSPackageInfo pkg, string path)>();
            for (int i = 0; i < manifest.Packages.Count; i++)
            {
                VFSPackageInfo pkg = manifest.Packages[i];
                if (!storage.TryResolveLocalPackage(pkg, out string localPath, out bool isPersistent))
                    continue;
                if (!isPersistent)
                    continue;
                if (storage.IsLocalPackageVerifiedFast(pkg, out _, out _))
                    continue;

                unverified.Add((pkg, localPath));
            }

            if (unverified.Count == 0)
                return;

            int workerCount = Math.Min(Math.Max(1, maxConcurrency), unverified.Count);
            int nextIndex = -1;

            async UniTask WorkerAsync()
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int idx = Interlocked.Increment(ref nextIndex);
                    if (idx >= unverified.Count)
                        return;

                    (VFSPackageInfo pkg, string path) item = unverified[idx];
                    bool valid = await storage.VerifyLocalPackageAsync(item.pkg, item.path, isPersistent: true, ct);
                    if (!valid)
                    {
                        storage.InvalidateVerifiedPackage(item.pkg, deleteCorruptedPersistentFile: true);
                        if (File.Exists(item.path))
                        {
                            throw new IOException(
                                $"WeakOnline 启动完整性校验发现损坏持久化包 '{item.pkg.FileName}' 且无法移除（可能为只读或被占用），已中止更新并回退旧版。");
                        }
                        Debug.LogWarning($"[VFS] WeakOnline 启动完整性校验发现损坏持久化包 '{item.pkg.FileName}'，已移除损坏副本并准备重新获取。");
                    }
                }
            }

            var tasks = new List<UniTask>(workerCount);
            for (int w = 0; w < workerCount; w++)
                tasks.Add(WorkerAsync());

            await UniTask.WhenAll(tasks);
            storage.FlushVerifiedCache();
        }

        private static bool IsAppVersionCompatible(VFSManifest manifest)
        {
            return manifest != null &&
                   string.Equals(manifest.AppVersion, VFSPaths.CurrentAppVersion, StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureAppVersionMatches(VFSManifest manifest, string sourceLabel)
        {
            if (!IsAppVersionCompatible(manifest))
            {
                throw new InvalidDataException(
                    $"{sourceLabel}应用版本不匹配（清单 AppVersion={manifest?.AppVersion}，当前客户端 AppVersion={VFSPaths.CurrentAppVersion}）。");
            }
        }

        /// <summary>
        /// 本地完整性回退链：持久化完整清单（永远优先，支持离线升级与离线回退） > 随包完整清单。
        /// 仅在应用版本 AppVersion 不匹配、损坏或缺包时安全回退随包，绝不自动清理持久化目录文件。
        /// </summary>
        private async UniTask<VFSManifest> LoadLocalCompleteManifestAsync(CancellationToken ct)
        {
            if (storage.TryReadPersistentManifest(out byte[] pBytes, out _))
            {
                try
                {
                    VFSManifest persistentManifest = VFSManifest.FromBinary(pBytes);
                    if (!IsAppVersionCompatible(persistentManifest))
                    {
                        Debug.LogWarning(
                            $"[VFS] 持久化清单应用版本不匹配（清单 AppVersion={persistentManifest.AppVersion}，当前客户端={VFSPaths.CurrentAppVersion}），已拦截并安全回退随包清单。");
                    }
                    else if (storage.AreAllPackagesLocallyPresent(persistentManifest, out string missing))
                    {
                        return persistentManifest;
                    }
                    else
                    {
                        Debug.LogWarning($"[VFS] 持久化清单引用的资源包不完整，安全回退随包清单（保留现有持久化文件）。原因: {missing}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[VFS] 持久化清单解析失败，安全回退随包清单: {ex.Message}");
                }
            }

            VFSManifestReadResult buildIn = await storage.ReadBuildInManifestAsync(ct);
            if (!buildIn.Success)
                throw new FileNotFoundException($"随包目录缺少有效的 version.txt 或对应清单文件: {VFSPaths.BuildInVersionFilePath}");

            VFSManifest buildInManifest = VFSManifest.FromBinary(buildIn.Bytes);
            if (!storage.AreAllPackagesLocallyPresent(buildInManifest, out string buildInMissing))
                throw new FileNotFoundException($"随包资源不完整: {buildInMissing}");

            return buildInManifest;
        }
    }
}
