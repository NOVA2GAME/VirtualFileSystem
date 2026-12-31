using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.PlayMode
{
    /// <summary>
    /// VFS v1.5.0 运行时全景可观测性回归测试：
    /// 覆盖关闭 Monitor 零追踪、启动前置激活、Basic 句柄追踪与基线 Diff、
    /// 反向持有链 HeldBy、后台异步磁盘覆盖率与可清理空间统计、以及在途下载快照。
    /// </summary>
    public sealed class VFSObservabilityPlayModeTests
    {
        private string tempRoot;
        private string buildInDir;
        private string persistentDir;
        private string bootConfigPath;
        private Func<IVFSBackend> originalEditorBackendFactory;

        [SetUp]
        public void SetUp()
        {
            VirtualFileSystem.Shutdown();
            originalEditorBackendFactory = VirtualFileSystem.EditorBackendFactory;

            tempRoot = Path.Combine(Path.GetTempPath(), "NovaVFS_ObsTest_" + Guid.NewGuid().ToString("N"));
            buildInDir = Path.Combine(tempRoot, "StreamingAssets", "Nova", VFSPaths.PlatformFolderName);
            persistentDir = Path.Combine(tempRoot, "AssetFiles");
            bootConfigPath = Path.Combine(tempRoot, "StreamingAssets", "Nova", VFSPaths.BootConfigFileName);

            Directory.CreateDirectory(buildInDir);
            Directory.CreateDirectory(persistentDir);

            VirtualFileSystem.EditorBackendFactory = null;
            VFSPaths.TestBuildInRootOverride = buildInDir;
            VFSPaths.TestPersistentRootOverride = persistentDir;
            VFSPaths.TestBootConfigPathOverride = bootConfigPath;
        }

        [TearDown]
        public void TearDown()
        {
            VirtualFileSystem.Shutdown();
            VirtualFileSystem.EditorBackendFactory = originalEditorBackendFactory;
            VFSPaths.TestBuildInRootOverride = null;
            VFSPaths.TestPersistentRootOverride = null;
            VFSPaths.TestBootConfigPathOverride = null;

            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }

        [UnityTest]
        public IEnumerator MonitorDisabled_ZeroTrackingOverhead_HandlesAndEventsStayEmpty() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", Encoding.UTF8.GetBytes("alpha_payload"))
            });
            WriteBootConfig(new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone,
                EnableRuntimeMonitor = false
            });

            await VirtualFileSystem.InitAsync();
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled);

            using (RawAssetHandle h = VirtualFileSystem.LoadRawFile("Data/A"))
            {
                Assert.IsTrue(h.IsSucceed);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                Assert.IsFalse(snap.IsDiagnosticsActive);
                Assert.AreEqual(0, snap.Handles.Count, "Monitor 关闭时不得追踪任何句柄。");
                Assert.AreEqual(0, snap.RecentEvents.Count, "Monitor 关闭时不得记录任何事件流水。");

                // 即使 Monitor 关闭，包级反向持有链与来源元数据仍可被精确查询
                Assert.AreEqual(1, snap.Packages.Count);
                Assert.AreEqual(VFSPackageSource.BuildIn, snap.Packages[0].Source);
                Assert.IsTrue(snap.Packages[0].HeldBy.Length >= 1);
                StringAssert.Contains("Asset:Data/A", snap.Packages[0].HeldBy[0]);
            }
        });

        [UnityTest]
        public IEnumerator MonitorEnabledViaBootConfig_CapturesPreInitEventsHandleBaselineAndClearsOnDisable() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", Encoding.UTF8.GetBytes("payload_a")),
                ("pkg_b", "Data/B", "guid_b", Encoding.UTF8.GetBytes("payload_b"))
            });
            WriteBootConfig(new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone,
                EnableRuntimeMonitor = true
            });

            await VirtualFileSystem.InitAsync();
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);

            VFSRuntimeSnapshot afterInit = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsTrue(afterInit.IsDiagnosticsActive);
            Assert.IsTrue(afterInit.RecentEvents.Count >= 2, "前置激活应捕获初始化开始与完成事件。");

            // 1. 持有句柄 A 后打基线
            RawAssetHandle hA = VirtualFileSystem.LoadRawFile("Data/A");
            Assert.IsTrue(hA.IsSucceed);
            VFSRuntimeMonitor.MarkBaseline();
            Assert.IsTrue(VFSRuntimeMonitor.HasBaseline);

            // 2. 基线后再加载句柄 B
            RawAssetHandle hB = VirtualFileSystem.LoadRawFile("Data/B");
            Assert.IsTrue(hB.IsSucceed);

            VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsTrue(snap.HasBaseline);
            Assert.AreEqual(2, snap.Handles.Count);

            VFSHandleSnapshot recA = FindHandle(snap.Handles, "Data/A");
            VFSHandleSnapshot recB = FindHandle(snap.Handles, "Data/B");
            Assert.AreEqual(VFSHandleOperationKind.LoadRawFile, recA.OperationKind);
            Assert.IsFalse(recA.IsNewSinceBaseline, "基线前持有的句柄不应标为 NEW。");
            Assert.IsTrue(recB.IsNewSinceBaseline, "基线后新建的句柄必须标为 NEW。");

            // 3. 释放句柄 B 后应立刻从活跃句柄表移除
            hB.Release();
            snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.AreEqual(1, snap.Handles.Count);
            Assert.AreEqual("Data/A", snap.Handles[0].VfsPath);

            // 4. 关闭 Monitor 后追踪表、基线与流水全部归零
            VFSRuntimeMonitor.SetEnabled(false);
            VFSRuntimeSnapshot disabledSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsFalse(disabledSnap.IsDiagnosticsActive);
            Assert.IsFalse(disabledSnap.HasBaseline);
            Assert.AreEqual(0, disabledSnap.Handles.Count);
            Assert.AreEqual(0, disabledSnap.RecentEvents.Count);

            hA.Release();
        });

        [UnityTest]
        public IEnumerator DiskCoverageAsync_ClassifiesBuildInPersistentMissingAndReclaimableBytes() => UniTask.ToCoroutine(async () =>
        {
            byte[] bytesA = Encoding.UTF8.GetBytes("buildin_only_payload_12345");
            byte[] bytesB = Encoding.UTF8.GetBytes("persistent_override_payload_67890");
            byte[] bytesC = Encoding.UTF8.GetBytes("missing_remote_only_payload_abcdef");

            string hashA = VFSUtility.ComputeMd5Hex(bytesA);
            string hashB = VFSUtility.ComputeMd5Hex(bytesB);
            string hashC = VFSUtility.ComputeMd5Hex(bytesC);

            var pkgA = new VFSPackageInfo("pkg_a", VFSPackageType.RawFile, hashA, (ulong)bytesA.Length, false, Array.Empty<string>());
            var pkgB = new VFSPackageInfo("pkg_b", VFSPackageType.RawFile, hashB, (ulong)bytesB.Length, false, Array.Empty<string>());
            var pkgC = new VFSPackageInfo("pkg_c", VFSPackageType.RawFile, hashC, (ulong)bytesC.Length, false, Array.Empty<string>());

            var manifest = new VFSManifest(
                "2.0.0",
                0L,
                new[] { pkgA, pkgB, pkgC },
                new[]
                {
                    new VFSAssetInfo("Data/A", "guid_a", "Assets/A.bytes", VFSAssetKind.RawFile, pkgA.PackageName),
                    new VFSAssetInfo("Data/B", "guid_b", "Assets/B.bytes", VFSAssetKind.RawFile, pkgB.PackageName),
                    new VFSAssetInfo("Data/C", "guid_c", "Assets/C.bytes", VFSAssetKind.RawFile, pkgC.PackageName)
                });
            byte[] manifestBytes = manifest.ToBinary();
            string manifestHash = VFSUtility.ComputeMd5Hex(manifestBytes);

            // 随包放 A；持久化放 B + 过期孤儿包 + 临时 .download 断点；C 缺失（仅远端）
            Directory.CreateDirectory(Path.Combine(buildInDir, VFSPaths.PackagesFolderName));
            File.WriteAllBytes(Path.Combine(buildInDir, VFSPaths.PackagesFolderName, pkgA.FileName), bytesA);

            Directory.CreateDirectory(Path.Combine(persistentDir, VFSPaths.PackagesFolderName));
            Directory.CreateDirectory(Path.Combine(persistentDir, VFSPaths.DownloadsFolderName));
            File.WriteAllBytes(Path.Combine(persistentDir, VFSPaths.PackagesFolderName, pkgB.FileName), bytesB);

            byte[] stalePkgBytes = new byte[1024];
            byte[] tempDlBytes = new byte[512];
            File.WriteAllBytes(Path.Combine(persistentDir, VFSPaths.PackagesFolderName, "stale_old_00000000000000000000000000000000.pkg"), stalePkgBytes);
            File.WriteAllBytes(Path.Combine(persistentDir, VFSPaths.DownloadsFolderName, "partial.pkg.download"), tempDlBytes);

            var remote = new StaticInMemoryRemoteSource("2.0.0", manifestBytes, manifestHash);
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Online,
                RemoteFileSource = remote
            });

            // 并发单飞调用 RefreshDiskCoverageAsync 不得触发 UniTask 重复续体异常，且两者均返回一致结果
            (VFSDiskCoverageSnapshot cov, VFSDiskCoverageSnapshot cov2) = await UniTask.WhenAll(
                VirtualFileSystem.RefreshDiskCoverageAsync(),
                VirtualFileSystem.RefreshDiskCoverageAsync());
            Assert.IsTrue(cov.IsComputed);
            Assert.IsTrue(cov2.IsComputed);
            Assert.AreEqual(cov.TotalManifestPackages, cov2.TotalManifestPackages);
            Assert.AreEqual(3, cov.TotalManifestPackages);
            Assert.AreEqual(1, cov.BuildInPackages);
            Assert.AreEqual((ulong)bytesA.Length, cov.BuildInBytes);
            Assert.AreEqual(1, cov.PersistentActivePackages);
            Assert.AreEqual((ulong)bytesB.Length, cov.PersistentActiveBytes);
            Assert.AreEqual(1, cov.MissingPackages);
            Assert.AreEqual((ulong)bytesC.Length, cov.MissingBytes);
            Assert.AreEqual(2, cov.LocalReadyPackages);
            Assert.AreEqual((ulong)tempDlBytes.Length, cov.PersistentDownloadTempBytes);
            Assert.AreEqual((ulong)(stalePkgBytes.Length + tempDlBytes.Length), cov.PersistentReclaimableBytes);
            Assert.AreEqual(2, cov.PersistentReclaimableFileCount);

            // 执行清理后可清理空间应归零
            await VirtualFileSystem.ClearUnusedCacheAsync();
            VFSDiskCoverageSnapshot afterClear = await VirtualFileSystem.RefreshDiskCoverageAsync();
            Assert.AreEqual(0UL, afterClear.PersistentReclaimableBytes);
            Assert.AreEqual(0UL, afterClear.PersistentDownloadTempBytes);
        });

        [UnityTest]
        public IEnumerator DownloadSnapshot_ReportsInFlightBatchAndConsumerCount() => UniTask.ToCoroutine(async () =>
        {
            byte[] payload = new byte[4096];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i & 0xFF);
            string hash = VFSUtility.ComputeMd5Hex(payload);

            var pkg = new VFSPackageInfo("pkg_stream", VFSPackageType.RawFile, hash, (ulong)payload.Length, false, Array.Empty<string>());
            var manifest = new VFSManifest(
                "3.0.0",
                0L,
                new[] { pkg },
                new[] { new VFSAssetInfo("Data/Stream", "guid_stream", "Assets/Stream.bytes", VFSAssetKind.RawFile, pkg.PackageName) });
            byte[] manifestBytes = manifest.ToBinary();
            string manifestHash = VFSUtility.ComputeMd5Hex(manifestBytes);

            var startedGate = new UniTaskCompletionSource();
            var releaseGate = new UniTaskCompletionSource();
            var remote = new GatedDownloadRemoteSource("3.0.0", manifestBytes, manifestHash, payload, startedGate, releaseGate);

            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Online,
                RemoteFileSource = remote
            });

            VFSDownloadHandle batch = VirtualFileSystem.CreateDownloadAll();
            Assert.AreEqual(1, batch.PendingPackageCount);
            batch.Start();

            // 同步发起第二个消费者（AsyncRawAssetHandle）共享同一在途下载，验证策略 X 消费者数 = 2
            AsyncRawAssetHandle rawHandle = VirtualFileSystem.LoadRawFileAsync("Data/Stream");
            await startedGate.Task;
            await UniTask.Yield();

            VFSRuntimeSnapshot midSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsTrue(midSnap.Downloads.CanDownload);
            Assert.IsTrue(midSnap.Downloads.SupportsRangeResume);
            Assert.AreEqual(1, midSnap.Downloads.ActiveBatchCount);
            Assert.AreEqual(1, midSnap.Downloads.InFlightPackageCount);
            Assert.AreEqual("pkg_stream", midSnap.Downloads.InFlightPackages[0].PackageName);
            Assert.AreEqual(2, midSnap.Downloads.InFlightPackages[0].ConsumerCount);
            Assert.AreEqual(2048UL, midSnap.Downloads.InFlightPackages[0].DownloadedBytes);

            // 放行完成下载
            releaseGate.TrySetResult();
            await batch;
            await rawHandle;
            Assert.IsTrue(batch.IsSucceed);
            Assert.IsTrue(rawHandle.IsSucceed);
            rawHandle.Release();

            VFSRuntimeSnapshot doneSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.AreEqual(0, doneSnap.Downloads.ActiveBatchCount);
            Assert.AreEqual(0, doneSnap.Downloads.InFlightPackageCount);
        });

        [UnityTest]
        public IEnumerator FailedLoad_UntracksHandleAndRecordsErrorEventWhenMonitorEnabled() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", Encoding.UTF8.GetBytes("ok"))
            });
            WriteBootConfig(new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone,
                EnableRuntimeMonitor = true
            });

            await VirtualFileSystem.InitAsync();
            VFSRuntimeMonitor.ClearEvents();

            // 加载不存在的路径：失败句柄不得残留在活跃句柄表中，同时应记入 Error 流水
            RawAssetHandle missing = VirtualFileSystem.LoadRawFile("Data/NotExist");
            Assert.IsFalse(missing.IsSucceed);
            Assert.AreEqual(VFSStatus.Failed, missing.Status);

            VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.AreEqual(0, snap.Handles.Count, "失败句柄不应作为活跃句柄产生泄漏误报。");
            Assert.IsTrue(snap.RecentEvents.Count >= 1);
            Assert.AreEqual(VFSDiagnosticEventLevel.Error, snap.RecentEvents[0].Level);
        });

        // =====================================================================
        // 辅助方法与 Mock 远端源
        // =====================================================================

        private static VFSHandleSnapshot FindHandle(IReadOnlyList<VFSHandleSnapshot> list, string vfsPath)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].VfsPath, vfsPath, StringComparison.OrdinalIgnoreCase))
                    return list[i];
            }
            Assert.Fail($"未找到路径为 '{vfsPath}' 的句柄快照。");
            return default;
        }

        private void WriteBootConfig(VFSBootConfig cfg)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(bootConfigPath));
            File.WriteAllText(bootConfigPath, cfg.ToXmlString(), new UTF8Encoding(false));
        }

        private static void WriteLocalPackageSet(
            string rootDir,
            string version,
            (string pkgName, string vfsPath, string guid, byte[] bytes)[] entries)
        {
            string pkgDir = Path.Combine(rootDir, VFSPaths.PackagesFolderName);
            string manifestDir = Path.Combine(rootDir, VFSPaths.ManifestFolderName, version);
            Directory.CreateDirectory(pkgDir);
            Directory.CreateDirectory(manifestDir);

            var pkgs = new List<VFSPackageInfo>(entries.Length);
            var assets = new List<VFSAssetInfo>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                var item = entries[i];
                string md5 = VFSUtility.ComputeMd5Hex(item.bytes);
                var pkg = new VFSPackageInfo(item.pkgName, VFSPackageType.RawFile, md5, (ulong)item.bytes.Length, false, Array.Empty<string>());
                pkgs.Add(pkg);
                assets.Add(new VFSAssetInfo(item.vfsPath, item.guid, $"Assets/{item.pkgName}.bytes", VFSAssetKind.RawFile, item.pkgName));
                File.WriteAllBytes(Path.Combine(pkgDir, pkg.FileName), item.bytes);
            }

            var manifest = new VFSManifest(version, 0L, pkgs, assets);
            byte[] bin = manifest.ToBinary();
            string hash = VFSUtility.ComputeMd5Hex(bin);
            File.WriteAllBytes(Path.Combine(manifestDir, VFSPaths.ManifestBinaryFileName), bin);
            File.WriteAllText(Path.Combine(manifestDir, VFSPaths.ManifestHashFileName), hash, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(rootDir, VFSPaths.VersionFileName), version, new UTF8Encoding(false));
        }

        private sealed class StaticInMemoryRemoteSource : IRemoteFileSource
        {
            private readonly string version;
            private readonly byte[] manifestBytes;
            private readonly string manifestHash;

            public bool SupportsRangeResume => true;

            public StaticInMemoryRemoteSource(string version, byte[] manifestBytes, string manifestHash)
            {
                this.version = version;
                this.manifestBytes = manifestBytes;
                this.manifestHash = manifestHash;
            }

            public UniTask<string> GetRemoteVersionAsync(CancellationToken ct = default) => UniTask.FromResult(version);
            public UniTask<string> GetManifestHashAsync(VFSVersion v, CancellationToken ct = default) => UniTask.FromResult(manifestHash);
            public UniTask<byte[]> DownloadManifestAsync(VFSVersion v, CancellationToken ct = default) => UniTask.FromResult(manifestBytes);
            public UniTask DownloadPackageAsync(VFSPackageInfo package, string tempSavePath, IProgress<ulong> downloadedBytesProgress = null, CancellationToken ct = default) =>
                throw new NotSupportedException();
        }

        private sealed class GatedDownloadRemoteSource : IRemoteFileSource
        {
            private readonly string version;
            private readonly byte[] manifestBytes;
            private readonly string manifestHash;
            private readonly byte[] payload;
            private readonly UniTaskCompletionSource startedGate;
            private readonly UniTaskCompletionSource releaseGate;

            public bool SupportsRangeResume => true;

            public GatedDownloadRemoteSource(
                string version,
                byte[] manifestBytes,
                string manifestHash,
                byte[] payload,
                UniTaskCompletionSource startedGate,
                UniTaskCompletionSource releaseGate)
            {
                this.version = version;
                this.manifestBytes = manifestBytes;
                this.manifestHash = manifestHash;
                this.payload = payload;
                this.startedGate = startedGate;
                this.releaseGate = releaseGate;
            }

            public UniTask<string> GetRemoteVersionAsync(CancellationToken ct = default) => UniTask.FromResult(version);
            public UniTask<string> GetManifestHashAsync(VFSVersion v, CancellationToken ct = default) => UniTask.FromResult(manifestHash);
            public UniTask<byte[]> DownloadManifestAsync(VFSVersion v, CancellationToken ct = default) => UniTask.FromResult(manifestBytes);

            public async UniTask DownloadPackageAsync(
                VFSPackageInfo package,
                string tempSavePath,
                IProgress<ulong> downloadedBytesProgress = null,
                CancellationToken ct = default)
            {
                downloadedBytesProgress?.Report((ulong)(payload.Length / 2));
                startedGate.TrySetResult();
                await releaseGate.Task.AttachExternalCancellation(ct);
                Directory.CreateDirectory(Path.GetDirectoryName(tempSavePath));
                File.WriteAllBytes(tempSavePath, payload);
                downloadedBytesProgress?.Report((ulong)payload.Length);
            }
        }
    }
}
