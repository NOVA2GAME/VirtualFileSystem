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
            CancellationToken ct = default)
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
                (VFSManifest manifest, byte[] bytes, string hash, bool matchedLocalPersistent) =
                    await FetchRemoteManifestInMemoryAsync(options.RemoteFileSource, ct);

                if (!matchedLocalPersistent)
                    storage.WritePersistentManifest(manifest.Version, bytes, hash);

                return new VFSInitResult(manifest, isFallbackOffline: false);
            }

            // WeakOnline：启动时尝试一次全量热更，全部新包校验通过才原子切换 version.txt 到新清单；否则安全回退本地完整旧版
            try
            {
                (VFSManifest remoteManifest, byte[] remoteBytes, string remoteHash, bool matchedLocalPersistent) =
                    await FetchRemoteManifestInMemoryAsync(options.RemoteFileSource, ct);

                var updateDlMgr = new VFSDownloadManager(
                    storage,
                    options.RemoteFileSource,
                    VFSPlayMode.Online,
                    options.MaxConcurrentDownloads);

                try
                {
                    VFSDownloadHandle dl = updateDlMgr.CreateBatchDownload(new List<VFSPackageInfo>(remoteManifest.Packages));
                    if (dl.PendingPackageCount > 0)
                    {
                        if (options.OnWeakOnlineUpdateAsync != null)
                        {
                            await options.OnWeakOnlineUpdateAsync(dl);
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

                        if (!dl.IsSucceed)
                        {
                            Debug.LogWarning($"[VFS] WeakOnline 启动更新未完成（状态={dl.Status}，原因={dl.Error}），已安全回退本地完整版本。");
                            VFSManifest fallback = await LoadLocalCompleteManifestAsync(ct);
                            return new VFSInitResult(fallback, isFallbackOffline: true);
                        }
                    }
                }
                finally
                {
                    updateDlMgr.Shutdown();
                }

                // 仅当全部新包本地齐全且校验通过后，才原子写入新清单并切换 version.txt（不自动删除旧包，由业务按需调用 ClearUnusedCacheAsync）
                if (!matchedLocalPersistent)
                    storage.WritePersistentManifest(remoteManifest.Version, remoteBytes, remoteHash);
                return new VFSInitResult(remoteManifest, isFallbackOffline: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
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

            // 1. 若持久化目录已有同 Hash 清单且应用版本匹配，直接复用
            if (storage.TryReadPersistentManifest(out byte[] pBytes, out string pHash) &&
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
