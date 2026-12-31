using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    internal sealed class VFSPackageEntry
    {
        public readonly VFSPackageInfo Info;
        public VFSStatus Status = VFSStatus.None;
        public int RefCount;
        public float LastZeroRefTime;
        public AssetBundle Bundle;
        public AssetBundleCreateRequest PendingCreateRequest;
        public string LocalFilePath;
        public VFSPackageSource Source;
        public string Error;
        public VFSSharedAsyncGate LoadGate;
        public CancellationTokenSource LoadCts;
        public int ActiveWaiterCount;
        public bool HasLoadingTask;

        public bool IsReady =>
            Status == VFSStatus.Succeed &&
            (Info.PackageType == VFSPackageType.RawFile ? !string.IsNullOrEmpty(LocalFilePath) : Bundle != null);

        public VFSPackageEntry(VFSPackageInfo info)
        {
            Info = info;
        }
    }

    /// <summary>
    /// VFS 包级生命周期仓库（internal）：
    /// 负责 AssetBundle / SceneBundle / RawFile 包的去重加载、同步接管在途本地异步请求、
    /// 常驻包预加载、引用计数与零引用空闲卸载。
    /// </summary>
    internal sealed class VFSPackageStore
    {
        private readonly VFSManifest manifest;
        private readonly IFileStorage storage;
        private readonly VFSDownloadManager downloadManager;
        private readonly Dictionary<string, VFSPackageEntry> packages =
            new Dictionary<string, VFSPackageEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> loadedResidentPackages =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool warmedUpCustomShaders;
        private bool isShutdown;

        public bool IsShutdown => isShutdown;

        public VFSPackageStore(VFSManifest manifest, IFileStorage storage, VFSDownloadManager downloadManager)
        {
            this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
            this.downloadManager = downloadManager ?? throw new ArgumentNullException(nameof(downloadManager));
        }

        public async UniTask LoadMonoScriptsResidentAsync(CancellationToken ct = default)
        {
            if (manifest.TryGetPackage(VFSManifest.MonoScriptsPackageName, out VFSPackageInfo monoPkg) && monoPkg.IsResident)
                await LoadSingleResidentPackageAsync(monoPkg, ct);
        }

        public async UniTask LoadResidentShadersAsync(bool warmUpVariants = true, CancellationToken ct = default)
        {
            List<VFSPackageInfo> residents = manifest.GetResidentPackages();
            for (int i = 0; i < residents.Count; i++)
            {
                VFSPackageInfo pkgInfo = residents[i];
                if (string.Equals(pkgInfo.PackageName, VFSManifest.MonoScriptsPackageName, StringComparison.OrdinalIgnoreCase))
                    continue;

                ct.ThrowIfCancellationRequested();
                VFSPackageEntry entry = await LoadSingleResidentPackageAsync(pkgInfo, ct);

                if (warmUpVariants &&
                    !warmedUpCustomShaders &&
                    entry.Bundle != null &&
                    string.Equals(entry.Info.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase))
                {
                    warmedUpCustomShaders = true;
                    ShaderVariantCollection[] collections = entry.Bundle.LoadAllAssets<ShaderVariantCollection>();
                    for (int c = 0; c < collections.Length; c++)
                    {
                        if (collections[c] != null && !collections[c].isWarmedUp)
                            collections[c].WarmUp();
                    }
                }
            }
        }

        private async UniTask<VFSPackageEntry> LoadSingleResidentPackageAsync(VFSPackageInfo pkgInfo, CancellationToken ct)
        {
            VFSPackageEntry entry = GetOrCreatePackageEntry(pkgInfo);
            if (loadedResidentPackages.Add(pkgInfo.PackageName))
                AddPackageRef(entry);

            await EnsurePackageLoadedAsync(entry, ct);
            return entry;
        }

        public bool IsLocallyReady(VFSAssetInfo info)
        {
            if (isShutdown || info == null)
                return false;

            List<VFSPackageInfo> deps = manifest.GetAllDependencies(info.PackageName, includeSelf: true);
            if (deps.Count == 0)
                return false;

            for (int i = 0; i < deps.Count; i++)
            {
                VFSPackageInfo pkgInfo = deps[i];
                if (packages.TryGetValue(pkgInfo.PackageName, out VFSPackageEntry entry) && entry.IsReady)
                    continue;

                if (!storage.TryResolveLocalPackage(pkgInfo, out _, out _))
                    return false;
            }

            return true;
        }

        public HashSet<string> GetProtectedPackageFileNames()
        {
            var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (VFSPackageEntry pkg in packages.Values)
            {
                if (pkg.RefCount > 0 || pkg.HasLoadingTask || pkg.PendingCreateRequest != null)
                    protectedFiles.Add(pkg.Info.FileName);
            }
            return protectedFiles;
        }

        public VFSPackageEntry GetOrCreatePackageEntry(VFSPackageInfo info)
        {
            if (!packages.TryGetValue(info.PackageName, out VFSPackageEntry entry))
            {
                entry = new VFSPackageEntry(info);
                packages.Add(info.PackageName, entry);
            }
            else if ((entry.Status == VFSStatus.Failed || entry.Status == VFSStatus.Canceled) && !entry.HasLoadingTask)
            {
                entry.Status = VFSStatus.None;
                entry.Error = null;
            }
            return entry;
        }

        public bool TryResolveAndVerifyLocalPackageSync(
            VFSPackageInfo pkgInfo,
            string targetLabel,
            out string localPath,
            out string error)
        {
            return TryResolveAndVerifyLocalPackageSync(pkgInfo, targetLabel, out localPath, out _, out error);
        }

        public bool TryResolveAndVerifyLocalPackageSync(
            VFSPackageInfo pkgInfo,
            string targetLabel,
            out string localPath,
            out VFSPackageSource source,
            out string error)
        {
            if (!storage.TryResolveLocalPackage(pkgInfo, out localPath, out bool isPersistent))
            {
                source = VFSPackageSource.Unknown;
                error = $"同步加载失败：{targetLabel} 尚未下载到本地（同步 API 不阻塞等待网络，请先预下载或改用异步 API）。";
                return false;
            }

            if (storage.VerifyLocalPackageSync(pkgInfo, localPath, isPersistent))
            {
                source = isPersistent ? VFSPackageSource.Persistent : VFSPackageSource.BuildIn;
                error = null;
                return true;
            }

            // 与异步路径对齐：若持久化副本 MD5 校验失败，清除缓存认证并尝试安全回退到随包目录副本
            if (isPersistent)
            {
                storage.InvalidateVerifiedPackage(pkgInfo, deleteCorruptedPersistentFile: false);
                string buildInPath = VFSPaths.GetBuildInPackagePath(pkgInfo.FileName);
                if (File.Exists(buildInPath) && (ulong)new FileInfo(buildInPath).Length == pkgInfo.Size)
                {
                    VFSDiagnosticsTracker.RecordEvent(
                        VFSDiagnosticEventLevel.Warning,
                        "Package",
                        $"同步加载发现持久化包校验失败，已回退随包副本: {pkgInfo.PackageName}");
                    localPath = buildInPath;
                    source = VFSPackageSource.BuildIn;
                    error = null;
                    return true;
                }
            }

            localPath = null;
            source = VFSPackageSource.Unknown;
            error = $"同步加载失败：{targetLabel} 本地文件校验失败。";
            return false;
        }

        public bool TryLoadPackageChainSync(string mainPackageName, out List<VFSPackageEntry> chain, out string error)
        {
            chain = null;
            List<VFSPackageInfo> depInfos = manifest.GetAllDependencies(mainPackageName, includeSelf: true);
            if (depInfos.Count == 0)
            {
                error = $"清单中未找到资源包: {mainPackageName}";
                return false;
            }

            // 先检查整条依赖链是否全部本地就绪，避免只加载一半后失败
            var localPaths = new string[depInfos.Count];
            var sources = new VFSPackageSource[depInfos.Count];
            var entries = new List<VFSPackageEntry>(depInfos.Count);

            for (int i = 0; i < depInfos.Count; i++)
            {
                VFSPackageEntry pkg = GetOrCreatePackageEntry(depInfos[i]);
                entries.Add(pkg);

                if (pkg.IsReady)
                    continue;

                // Unity 官方支持的同步接管机制：当本地 AssetBundle.LoadFromFileAsync 尚未完成时，
                // 直接访问 AssetBundleCreateRequest.assetBundle 会在主线程阻塞直至加载完成并返回同一句柄，
                // 不会触发重复加载同一 AB 文件的冲突报错。
                if (pkg.PendingCreateRequest != null)
                    continue;

                if (!TryResolveAndVerifyLocalPackageSync(pkg.Info, $"资源包 '{pkg.Info.PackageName}'", out string localPath, out VFSPackageSource src, out error))
                    return false;

                localPaths[i] = localPath;
                sources[i] = src;
            }

            // 全部本地就绪，依次同步加载（或同步接管在途本地异步请求）
            for (int i = 0; i < entries.Count; i++)
            {
                VFSPackageEntry pkg = entries[i];
                if (pkg.IsReady)
                    continue;

                if (pkg.PendingCreateRequest != null)
                {
                    AssetBundle ab = pkg.PendingCreateRequest.assetBundle;
                    pkg.PendingCreateRequest = null;
                    if (ab == null)
                    {
                        storage.InvalidateVerifiedPackage(pkg.Info, deleteCorruptedPersistentFile: false);
                        pkg.Status = VFSStatus.Failed;
                        error = $"同步接管 AssetBundle 失败: {pkg.Info.PackageName}";
                        return false;
                    }
                    pkg.Bundle = ab;
                    pkg.Status = VFSStatus.Succeed;
                    continue;
                }

                if (pkg.Info.PackageType == VFSPackageType.RawFile)
                {
                    pkg.LocalFilePath = localPaths[i];
                    pkg.Source = sources[i];
                    pkg.Status = VFSStatus.Succeed;
                }
                else
                {
                    AssetBundle ab = AssetBundle.LoadFromFile(localPaths[i]);
                    if (ab == null)
                    {
                        storage.InvalidateVerifiedPackage(pkg.Info, deleteCorruptedPersistentFile: false);
                        pkg.Status = VFSStatus.Failed;
                        error = $"AssetBundle.LoadFromFile 失败: {localPaths[i]}";
                        return false;
                    }
                    pkg.Bundle = ab;
                    pkg.LocalFilePath = localPaths[i];
                    pkg.Source = sources[i];
                    pkg.Status = VFSStatus.Succeed;
                }
            }

            chain = entries;
            error = null;
            return true;
        }

        public async UniTask EnsurePackageLoadedAsync(VFSPackageEntry pkg, CancellationToken ct)
        {
            if (pkg.IsReady)
                return;

            ct.ThrowIfCancellationRequested();

            if (!pkg.HasLoadingTask)
            {
                pkg.Status = VFSStatus.Loading;
                pkg.HasLoadingTask = true;
                pkg.LoadGate = new VFSSharedAsyncGate();
                var sharedCts = new CancellationTokenSource();
                pkg.LoadCts = sharedCts;
                LoadPackageCoreAsync(pkg, pkg.LoadGate, sharedCts).Forget();
            }

            VFSSharedAsyncGate gate = pkg.LoadGate;
            pkg.ActiveWaiterCount++;
            try
            {
                if (gate != null)
                    await gate.WaitAsync(ct);
            }
            finally
            {
                pkg.ActiveWaiterCount--;
                if (pkg.ActiveWaiterCount <= 0 && pkg.HasLoadingTask)
                {
                    CancellationTokenSource sharedCts = pkg.LoadCts;
                    if (sharedCts != null && !sharedCts.IsCancellationRequested)
                        sharedCts.Cancel();
                }
            }

            if (pkg.Status != VFSStatus.Succeed)
                throw new InvalidOperationException(pkg.Error ?? $"资源包加载失败: {pkg.Info.PackageName}");
        }

        private async UniTaskVoid LoadPackageCoreAsync(
            VFSPackageEntry pkg,
            VFSSharedAsyncGate gate,
            CancellationTokenSource sharedCts)
        {
            CancellationToken sharedCt = sharedCts.Token;
            try
            {
                string localPath = await downloadManager.EnsurePackageLocalAsync(pkg.Info, null, sharedCt);
                if (isShutdown)
                    throw new OperationCanceledException("VFS 已关闭。");

                if (pkg.IsReady)
                    return;

                if (pkg.Info.PackageType == VFSPackageType.RawFile)
                {
                    pkg.LocalFilePath = localPath;
                    pkg.Source = ResolveSourceFromPath(localPath);
                    pkg.Status = VFSStatus.Succeed;
                    pkg.Error = null;
                    return;
                }

                pkg.LocalFilePath = localPath;
                pkg.Source = ResolveSourceFromPath(localPath);
                AssetBundleCreateRequest req = AssetBundle.LoadFromFileAsync(localPath);
                pkg.PendingCreateRequest = req;
                await req;

                // 若等待期间已被同步加载接管，直接返回
                if (pkg.Status == VFSStatus.Succeed && pkg.Bundle != null)
                {
                    pkg.PendingCreateRequest = null;
                    return;
                }

                AssetBundle ab = req.assetBundle;
                pkg.PendingCreateRequest = null;

                if (isShutdown)
                {
                    if (ab != null)
                        ab.Unload(true);
                    throw new OperationCanceledException("VFS 已关闭。");
                }

                if (ab == null)
                {
                    storage.InvalidateVerifiedPackage(pkg.Info, deleteCorruptedPersistentFile: false);
                    throw new IOException($"AssetBundle.LoadFromFileAsync 返回空对象: {localPath}");
                }

                pkg.Bundle = ab;
                pkg.LocalFilePath = localPath;
                pkg.Status = VFSStatus.Succeed;
                pkg.Error = null;
            }
            catch (OperationCanceledException)
            {
                pkg.PendingCreateRequest = null;
                // 守卫：防止异步前置校验/下载阶段的迟到取消覆写已被并发同步加载置为 Ready 的包状态
                if (!pkg.IsReady)
                {
                    pkg.Status = VFSStatus.Canceled;
                    pkg.Error = "资源包加载已取消。";
                }
            }
            catch (Exception ex)
            {
                pkg.PendingCreateRequest = null;
                if (!pkg.IsReady)
                {
                    pkg.Status = VFSStatus.Failed;
                    pkg.Error = ex.Message;
                }
            }
            finally
            {
                pkg.HasLoadingTask = false;
                if (ReferenceEquals(pkg.LoadCts, sharedCts))
                    pkg.LoadCts = null;
                sharedCts.Dispose();
                gate.Complete();
            }
        }

        public void AddPackageRef(VFSPackageEntry pkg)
        {
            pkg.RefCount++;
            pkg.LastZeroRefTime = 0f;
        }

        public void ReleasePackageRef(VFSPackageEntry pkg)
        {
            if (pkg.RefCount > 0)
                pkg.RefCount--;

            if (pkg.RefCount == 0)
                pkg.LastZeroRefTime = Time.realtimeSinceStartup;
        }

        public void ReleasePinnedPackages(List<VFSPackageEntry> pinnedEntries)
        {
            for (int i = 0; i < pinnedEntries.Count; i++)
                ReleasePackageRef(pinnedEntries[i]);
            pinnedEntries.Clear();
        }

        public int UnloadZeroRefPackages(float minIdleSeconds, float currentTime)
        {
            List<string> toRemove = null;
            foreach (KeyValuePair<string, VFSPackageEntry> kvp in packages)
            {
                VFSPackageEntry pkg = kvp.Value;
                if (pkg.Info.IsResident || pkg.RefCount > 0 || pkg.HasLoadingTask || pkg.PendingCreateRequest != null)
                    continue;

                if (minIdleSeconds > 0f && (currentTime - pkg.LastZeroRefTime) < minIdleSeconds)
                    continue;

                if (pkg.Bundle != null)
                {
                    pkg.Bundle.Unload(true);
                    pkg.Bundle = null;
                }
                pkg.LocalFilePath = null;
                if (toRemove == null)
                    toRemove = new List<string>();
                toRemove.Add(kvp.Key);
            }

            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    packages.Remove(toRemove[i]);
                return toRemove.Count;
            }

            return 0;
        }

        public List<string> CollectLoadedPackageNames()
        {
            var names = new List<string>(packages.Count);
            foreach (KeyValuePair<string, VFSPackageEntry> kvp in packages)
            {
                if (kvp.Value.IsReady)
                    names.Add(kvp.Key);
            }
            return names;
        }

        public List<VFSPackageSnapshot> CaptureSnapshots(
            Dictionary<string, List<string>> reverseHolders = null,
            float idleUnloadDelaySeconds = 0f,
            float currentRealtime = 0f)
        {
            var pkgSnapshots = new List<VFSPackageSnapshot>(packages.Count);
            foreach (VFSPackageEntry pkg in packages.Values)
            {
                float idleSeconds = 0f;
                float idleRemaining = -1f;
                if (!pkg.Info.IsResident && pkg.RefCount == 0 && pkg.LastZeroRefTime > 0f && currentRealtime > 0f)
                {
                    idleSeconds = Math.Max(0f, currentRealtime - pkg.LastZeroRefTime);
                    if (idleUnloadDelaySeconds > 0f)
                        idleRemaining = Math.Max(0f, idleUnloadDelaySeconds - idleSeconds);
                }

                string[] heldBy;
                List<string> holderList = null;
                if (reverseHolders != null)
                    reverseHolders.TryGetValue(pkg.Info.PackageName, out holderList);

                if (pkg.Info.IsResident)
                {
                    int extra = holderList != null ? holderList.Count : 0;
                    heldBy = new string[1 + extra];
                    heldBy[0] = "Resident";
                    for (int i = 0; i < extra; i++)
                        heldBy[i + 1] = holderList[i];
                }
                else if (holderList != null && holderList.Count > 0)
                {
                    heldBy = holderList.ToArray();
                }
                else
                {
                    heldBy = Array.Empty<string>();
                }

                pkgSnapshots.Add(new VFSPackageSnapshot(
                    pkg.Info.PackageName,
                    pkg.Info.PackageType,
                    pkg.Status,
                    pkg.RefCount,
                    pkg.Info.Size,
                    pkg.Info.IsResident,
                    pkg.Info.Dependencies,
                    pkg.Source,
                    idleSeconds,
                    idleRemaining,
                    heldBy));
            }
            return pkgSnapshots;
        }

        private static VFSPackageSource ResolveSourceFromPath(string localPath)
        {
            if (string.IsNullOrEmpty(localPath))
                return VFSPackageSource.Unknown;

            string normPath = localPath.Replace('/', '\\');
            string persistentDir = VFSPaths.PersistentPackagesDirectory.Replace('/', '\\');
            if (!persistentDir.EndsWith("\\", StringComparison.Ordinal))
                persistentDir += "\\";
            if (normPath.StartsWith(persistentDir, StringComparison.OrdinalIgnoreCase))
                return VFSPackageSource.Persistent;

            string buildInDir = VFSPaths.BuildInPackagesDirectory.Replace('/', '\\');
            if (!buildInDir.EndsWith("\\", StringComparison.Ordinal))
                buildInDir += "\\";
            if (normPath.StartsWith(buildInDir, StringComparison.OrdinalIgnoreCase))
                return VFSPackageSource.BuildIn;

            return VFSPackageSource.Unknown;
        }

        public void Shutdown()
        {
            if (isShutdown)
                return;

            isShutdown = true;
            loadedResidentPackages.Clear();

            foreach (VFSPackageEntry pkg in packages.Values)
            {
                CancellationTokenSource sharedCts = pkg.LoadCts;
                if (sharedCts != null && !sharedCts.IsCancellationRequested)
                {
                    try { sharedCts.Cancel(); } catch { }
                }

                if (pkg.Bundle != null)
                {
                    pkg.Bundle.Unload(true);
                    pkg.Bundle = null;
                }
                pkg.LocalFilePath = null;
            }
            packages.Clear();
        }
    }
}
