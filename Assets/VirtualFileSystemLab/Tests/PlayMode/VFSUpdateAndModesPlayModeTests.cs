using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.PlayMode
{
    /// <summary>
    /// 第二阶段第 3 步 PlayMode 回归套件：
    /// 覆盖 Standalone / WeakOnline / Online 三模式完整边界、真实本地 HTTP 206 Range（方案 B）与 HTTP 200 降级流式写盘（方案 A）、
    /// 暂停立即中止与策略 X 共享依赖消费者计数，以及持久化缓存统计与安全清理。
    /// </summary>
    public sealed class VFSUpdateAndModesPlayModeTests
    {
        private string tempRoot;
        private string buildInDir;
        private string persistentDir;
        private string remoteDir;
        private Func<IVFSBackend> originalEditorBackendFactory;

        [SetUp]
        public void SetUp()
        {
            VirtualFileSystem.Shutdown();
            originalEditorBackendFactory = VirtualFileSystem.EditorBackendFactory;

            tempRoot = Path.Combine(Path.GetTempPath(), "NovaVFS_ModesTest_" + Guid.NewGuid().ToString("N"));
            buildInDir = Path.Combine(tempRoot, "BuildIn");
            persistentDir = Path.Combine(tempRoot, "Persistent");
            remoteDir = Path.Combine(tempRoot, "Remote");
            Directory.CreateDirectory(buildInDir);
            Directory.CreateDirectory(persistentDir);
            Directory.CreateDirectory(remoteDir);

            // 强制走真实 RuntimeBundleBackend
            VirtualFileSystem.EditorBackendFactory = null;
            VFSPaths.TestBuildInRootOverride = buildInDir;
            VFSPaths.TestPersistentRootOverride = persistentDir;
        }

        [TearDown]
        public void TearDown()
        {
            VirtualFileSystem.Shutdown();
            VirtualFileSystem.EditorBackendFactory = originalEditorBackendFactory;
            VFSPaths.TestBuildInRootOverride = null;
            VFSPaths.TestPersistentRootOverride = null;
            VFSPaths.TestAppVersionOverride = null;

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
        public IEnumerator Standalone_OfflinePatchOverride_AndIncompletePatchFallbackPreservesFiles() => UniTask.ToCoroutine(async () =>
        {
            byte[] v1A = CreateDeterministicBytes(16 * 1024, 1);
            byte[] v1B = CreateDeterministicBytes(16 * 1024, 2);
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", v1A),
                ("pkg_b", "Data/B", "guid_b", v1B)
            });

            // 1. 完整离线覆盖（只更新 pkg_a，pkg_b 自动复用随包）
            byte[] v2A = CreateDeterministicBytes(18 * 1024, 11);
            VFSManifest v2Manifest = BuildManifest("1.1.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", v2A),
                ("pkg_b", "Data/B", "guid_b", v1B)
            });
            WriteManifestFiles(persistentDir, v2Manifest);
            WritePackageFile(persistentDir, v2Manifest.Packages[0], v2A);

            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            Assert.AreEqual("1.1.0", VirtualFileSystem.CurrentManifestVersion);
            Assert.IsFalse(VirtualFileSystem.IsFallbackOffline);
            using (RawAssetHandle hA = VirtualFileSystem.LoadRawFile("Data/A"))
            using (RawAssetHandle hB = VirtualFileSystem.LoadRawFile("Data/B"))
            {
                Assert.IsTrue(hA.IsSucceed);
                Assert.IsTrue(hB.IsSucceed);
                CollectionAssert.AreEqual(v2A, hA.ReadAllBytes());
                CollectionAssert.AreEqual(v1B, hB.ReadAllBytes());
            }
            VirtualFileSystem.Shutdown();

            // 2. 模拟用户离线拷漏 pkg_b（修改 v1.2.0 要求新 pkg_b 但未拷入），应安全回退随包 1.0.0，且保留已拷入的新 pkg_a 不被删掉
            byte[] v3B = CreateDeterministicBytes(20 * 1024, 22);
            VFSManifest v3Manifest = BuildManifest("1.2.0", new[]
            {
                ("pkg_a", "Data/A", "guid_a", v2A),
                ("pkg_b", "Data/B", "guid_b", v3B)
            });
            WriteManifestFiles(persistentDir, v3Manifest);

            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion, "缺包离线补丁必须安全回退随包版本。");

            string existingPatchPkgA = Path.Combine(persistentDir, VFSPaths.PackagesFolderName, v2Manifest.Packages[0].FileName);
            Assert.IsTrue(File.Exists(existingPatchPkgA), "回退随包版本时绝不应误删持久化目录中已拷入的文件。");
        });

        [UnityTest]
        public IEnumerator WeakOnline_FullUpdateWithProgressCallback_CommitsAtomicallyWithoutAutoCleanup() => UniTask.ToCoroutine(async () =>
        {
            byte[] v1Data = CreateDeterministicBytes(24 * 1024, 3);
            WriteLocalPackageSet(buildInDir, "1.0.0", new[] { ("pkg_main", "Data/Main", "guid_m", v1Data) });

            // 预先在持久化目录留一个旧版包与旧版清单目录，验证更新成功后不自动清理，仅在业务主动调用 ClearUnusedCacheAsync 后清理
            string obsoletePkgPath = Path.Combine(persistentDir, VFSPaths.PackagesFolderName, "obsolete_00000000000000000000000000000000.pkg");
            Directory.CreateDirectory(Path.GetDirectoryName(obsoletePkgPath));
            File.WriteAllBytes(obsoletePkgPath, new byte[1024]);

            byte[] v2Data = CreateDeterministicBytes(32 * 1024, 33);
            WriteRemoteRelease(remoteDir, "1.1.0", new[] { ("pkg_main", "Data/Main", "guid_m", v2Data) });

            using (var server = new LocalVfsHttpTestServer(remoteDir))
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 8 * 1024, maxRetries: 1);
                bool callbackInvoked = false;
                ulong reportedTotalBytes = 0;

                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.WeakOnline,
                    RemoteFileSource = remote,
                    OnWeakOnlineUpdateAsync = async dl =>
                    {
                        callbackInvoked = true;
                        reportedTotalBytes = dl.TotalBytes;
                        Assert.AreEqual(1, dl.PendingPackageCount);
                        Assert.AreEqual(VFSStatus.None, dl.Status, "回调收到时句柄应尚未启动，便于弹窗确认。");
                        dl.Start();
                        await dl;
                    }
                });

                Assert.IsTrue(callbackInvoked);
                Assert.AreEqual((ulong)v2Data.Length, reportedTotalBytes);
                Assert.AreEqual("1.1.0", VirtualFileSystem.CurrentManifestVersion);
                Assert.IsFalse(VirtualFileSystem.IsFallbackOffline);
                Assert.IsTrue(File.Exists(obsoletePkgPath), "初始化更新成功后绝不应默认自动删除旧包，保留给业务自主决定清理时机。");

                using (RawAssetHandle h = VirtualFileSystem.LoadRawFile("Data/Main"))
                {
                    Assert.IsTrue(h.IsSucceed, h.Error);
                    CollectionAssert.AreEqual(v2Data, h.ReadAllBytes());
                }

                // 业务显式调用 ClearUnusedCacheAsync 后再清理废弃旧包
                await VirtualFileSystem.ClearUnusedCacheAsync();
                Assert.IsFalse(File.Exists(obsoletePkgPath), "业务显式调用 ClearUnusedCacheAsync 后应清理废弃旧包。");
            }
        });

        [UnityTest]
        public IEnumerator WeakOnline_UserSkipsUpdateOrServerOffline_FallsBackToLocalAndPreservesPartialResume() => UniTask.ToCoroutine(async () =>
        {
            byte[] v1Data = CreateDeterministicBytes(16 * 1024, 5);
            WriteLocalPackageSet(buildInDir, "1.0.0", new[] { ("pkg_main", "Data/Main", "guid_m", v1Data) });

            byte[] v2Data = CreateDeterministicBytes(40 * 1024, 55);
            VFSManifest v2Manifest = WriteRemoteRelease(remoteDir, "1.1.0", new[] { ("pkg_main", "Data/Main", "guid_m", v2Data) });

            // 在持久化 Downloads 预先放入一个未下完的 .download 断点文件，验证跳过/断网回退绝不误删它
            string partialResumePath = Path.Combine(
                persistentDir,
                VFSPaths.DownloadsFolderName,
                v2Manifest.Packages[0].FileName + VFSPaths.DownloadTempExtension);
            Directory.CreateDirectory(Path.GetDirectoryName(partialResumePath));
            File.WriteAllBytes(partialResumePath, v2Data.Take(8 * 1024).ToArray());

            using (var server = new LocalVfsHttpTestServer(remoteDir))
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 8 * 1024, maxRetries: 0);

                // 1. 用户在回调中点击“跳过更新”（Cancel）-> 安全回退 1.0.0 且保留断点
                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.WeakOnline,
                    RemoteFileSource = remote,
                    OnWeakOnlineUpdateAsync = dl =>
                    {
                        dl.Cancel();
                        return UniTask.CompletedTask;
                    }
                });

                Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);
                Assert.IsTrue(VirtualFileSystem.IsFallbackOffline);
                Assert.IsTrue(File.Exists(partialResumePath), "跳过更新回退旧版时必须保留 .download 断点。");
                VirtualFileSystem.Shutdown();

                // 2. 服务端断网 -> 同样无感回退 1.0.0 且保留断点
                server.SimulateOffline = true;
                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.WeakOnline,
                    RemoteFileSource = remote
                });

                Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);
                Assert.IsTrue(VirtualFileSystem.IsFallbackOffline);
                Assert.IsTrue(File.Exists(partialResumePath));
            }
        });

        [UnityTest]
        public IEnumerator WeakOnline_AfterInit_RuntimeDisallowsNetworkDownload() => UniTask.ToCoroutine(async () =>
        {
            byte[] v1Data = CreateDeterministicBytes(12 * 1024, 7);
            VFSManifest v1 = WriteLocalPackageSet(buildInDir, "1.0.0", new[] { ("pkg_a", "Data/A", "guid_a", v1Data) });
            WriteRemoteRelease(remoteDir, "1.0.0", new[] { ("pkg_a", "Data/A", "guid_a", v1Data) });

            using (var server = new LocalVfsHttpTestServer(remoteDir))
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 4 * 1024, maxRetries: 0);
                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.WeakOnline,
                    RemoteFileSource = remote
                });

                int requestsBeforeLoad = server.TotalRequests;

                // 故意删掉本地随包文件模拟缺失，验证 WeakOnline 进入运行期后等同纯离线，绝不再发任何网络请求
                File.Delete(Path.Combine(buildInDir, VFSPaths.PackagesFolderName, v1.Packages[0].FileName));

                using (AsyncRawAssetHandle h = VirtualFileSystem.LoadRawFileAsync("Data/A"))
                {
                    await h;
                    Assert.IsFalse(h.IsSucceed, "WeakOnline 运行期禁止发起边玩边下。");
                }

                Assert.AreEqual(requestsBeforeLoad, server.TotalRequests, "WeakOnline 进入运行期后不应再发起远端 HTTP 请求。");
            }
        });

        [UnityTest]
        public IEnumerator Online_ServerUnreachableThrows_AndOnDemandStreamingPlusPrefixDownloadWorks() => UniTask.ToCoroutine(async () =>
        {
            byte[] coreBytes = CreateDeterministicBytes(10 * 1024, 1);
            byte[] lvl1Bytes = CreateDeterministicBytes(14 * 1024, 2);
            byte[] lvl2Bytes = CreateDeterministicBytes(18 * 1024, 3);

            // 随包仅含 1.0.0 的 core，远端 1.1.0 新增 Level01 与 Level02
            WriteLocalPackageSet(buildInDir, "1.0.0", new[] { ("pkg_core", "Core/Boot", "guid_core", coreBytes) });
            WriteRemoteRelease(remoteDir, "1.1.0", new[]
            {
                ("pkg_core", "Core/Boot", "guid_core", coreBytes),
                ("pkg_l1", "Level01/Map", "guid_l1", lvl1Bytes),
                ("pkg_l2", "Level02/Map", "guid_l2", lvl2Bytes)
            });

            using (var server = new LocalVfsHttpTestServer(remoteDir))
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 4 * 1024, maxRetries: 0);

                // 1. Online 断网必须直接抛异常，绝不降级旧版
                server.SimulateOffline = true;
                bool threw = false;
                try
                {
                    await VirtualFileSystem.InitAsync(new VFSInitOptions
                    {
                        PlayMode = VFSPlayMode.Online,
                        RemoteFileSource = remote
                    });
                }
                catch
                {
                    threw = true;
                }
                Assert.IsTrue(threw, "Online 模式远端不可达时 InitAsync 必须失败抛异常。");
                Assert.IsFalse(VirtualFileSystem.IsInitialized);

                // 2. 恢复网络后初始化成功
                server.SimulateOffline = false;
                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.Online,
                    RemoteFileSource = remote
                });
                Assert.AreEqual("1.1.0", VirtualFileSystem.CurrentManifestVersion);
                Assert.IsTrue(VirtualFileSystem.IsLocallyReady("Core/Boot"));
                Assert.IsFalse(VirtualFileSystem.IsLocallyReady("Level01/Map"));
                Assert.IsFalse(VirtualFileSystem.IsLocallyReady("Level02/Map"));

                // 同步加载未下载到本地的包直接返回 Failed，绝不阻塞网络
                using (RawAssetHandle syncMissing = VirtualFileSystem.LoadRawFile("Level01/Map"))
                {
                    Assert.IsFalse(syncMissing.IsSucceed);
                    Assert.AreEqual(VFSStatus.Failed, syncMissing.Status);
                }

                // 3. 按目录前缀仅预下载 Level01
                VFSDownloadHandle dlL1 = VirtualFileSystem.CreateDownloadByPrefix("Level01");
                Assert.AreEqual(1, dlL1.PendingPackageCount);
                Assert.AreEqual((ulong)lvl1Bytes.Length, dlL1.TotalBytes);
                dlL1.Start();
                await dlL1;
                Assert.IsTrue(dlL1.IsSucceed, dlL1.Error);
                Assert.IsTrue(VirtualFileSystem.IsLocallyReady("Level01/Map"));
                Assert.IsFalse(VirtualFileSystem.IsLocallyReady("Level02/Map"));

                // 4. Level02 走边玩边下（异步加载自动下载并校验）
                using (AsyncRawAssetHandle asyncL2 = VirtualFileSystem.LoadRawFileAsync("Level02/Map"))
                {
                    await asyncL2;
                    Assert.IsTrue(asyncL2.IsSucceed, asyncL2.Error);
                    CollectionAssert.AreEqual(lvl2Bytes, asyncL2.ReadAllBytes());
                }
                Assert.IsTrue(VirtualFileSystem.IsLocallyReady("Level02/Map"));
            }
        });

        [UnityTest]
        public IEnumerator HttpRange206_OptionB_ImmediatePauseResumesFromDownloadFile() => UniTask.ToCoroutine(async () =>
        {
            byte[] bigRaw = CreateDeterministicBytes(64 * 1024, 77); // 4 个 16KB 分块
            VFSManifest remoteManifest = WriteRemoteRelease(remoteDir, "1.0.0", new[] { ("pkg_big", "Data/Big", "guid_big", bigRaw) });

            using (var server = new LocalVfsHttpTestServer(remoteDir) { SupportRange = true, PerChunkDelayMs = 40 })
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 16 * 1024, maxRetries: 1);
                await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Online, RemoteFileSource = remote });

                VFSDownloadHandle dl = VirtualFileSystem.CreateDownloadAll();
                dl.Start();

                // 等待至少 1 个 16KB 分块落盘后立即 Pause（方案 B）
                string tempDownloadPath = Path.Combine(
                    persistentDir,
                    VFSPaths.DownloadsFolderName,
                    remoteManifest.Packages[0].FileName + VFSPaths.DownloadTempExtension);

                float deadline = Time.realtimeSinceStartup + 5f;
                while ((!File.Exists(tempDownloadPath) || new FileInfo(tempDownloadPath).Length < 16 * 1024) &&
                       !dl.IsDone &&
                       Time.realtimeSinceStartup < deadline)
                {
                    await UniTask.Yield();
                }

                dl.Pause();
                Assert.IsTrue(dl.IsPaused);
                Assert.IsTrue(remote.SupportsRangeResume);
                Assert.Greater(server.Range206Count, 0);

                // 等待当前请求中止并确认 .download 断点文件保留且进度非零
                await UniTask.Delay(120);
                Assert.IsTrue(File.Exists(tempDownloadPath), "方案 B 暂停后必须保留已落盘的 .download 断点文件。");
                long pausedBytes = new FileInfo(tempDownloadPath).Length;
                Assert.GreaterOrEqual(pausedBytes, 16 * 1024);

                int rangeCountAtPause = server.Range206Count;
                dl.Resume();
                await dl;
                Assert.IsTrue(dl.IsSucceed, dl.Error);

                // 验证恢复后从断点续传（不是从 0 重下全部 4 块）
                string resumedFirstRange = server.GetRequestedRangeAt(rangeCountAtPause);
                Assert.IsFalse(resumedFirstRange.StartsWith("bytes=0-", StringComparison.Ordinal),
                    $"方案 B 恢复后应从断点续传，而非从 0 重下（实际 Range={resumedFirstRange}）。");

                using (RawAssetHandle h = VirtualFileSystem.LoadRawFile("Data/Big"))
                {
                    Assert.IsTrue(h.IsSucceed, h.Error);
                    CollectionAssert.AreEqual(bigRaw, h.ReadAllBytes());
                }
            }
        });

        [UnityTest]
        public IEnumerator HttpNonRange200_OptionA_AutoDegradesStreamingAndPauseDiscardsIncomplete() => UniTask.ToCoroutine(async () =>
        {
            byte[] pkg1 = CreateDeterministicBytes(16 * 1024, 10);
            byte[] pkg2 = CreateDeterministicBytes(64 * 1024, 20);
            VFSManifest remoteManifest = WriteRemoteRelease(remoteDir, "1.0.0", new[]
            {
                ("pkg_1", "Data/P1", "guid_p1", pkg1),
                ("pkg_2", "Data/P2", "guid_p2", pkg2)
            });

            // 模拟不支持 Range 的服务器（始终返回 HTTP 200 整包，并慢速分片流式下发）
            using (var server = new LocalVfsHttpTestServer(remoteDir) { SupportRange = false, PerChunkDelayMs = 45 })
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 8 * 1024, maxRetries: 1);
                await VirtualFileSystem.InitAsync(new VFSInitOptions
                {
                    PlayMode = VFSPlayMode.Online,
                    RemoteFileSource = remote,
                    MaxConcurrentDownloads = 1
                });

                // 先下完 pkg_1，触发自动探测为不支持 Range（方案 A）
                VFSDownloadHandle dl1 = VirtualFileSystem.CreateDownload("Data/P1");
                dl1.Start();
                await dl1;
                Assert.IsTrue(dl1.IsSucceed, dl1.Error);
                Assert.IsFalse(remote.SupportsRangeResume, "服务端返回 HTTP 200 后应自动探测并降级为不支持 Range（方案 A）。");

                // 再下 pkg_2，中途 Pause：立即中止并删除未完成的临时文件
                VFSDownloadHandle dl2 = VirtualFileSystem.CreateDownload("Data/P2");
                dl2.Start();

                string tempPkg2 = Path.Combine(
                    persistentDir,
                    VFSPaths.DownloadsFolderName,
                    remoteManifest.Packages[1].FileName + VFSPaths.DownloadTempExtension);

                float deadline = Time.realtimeSinceStartup + 5f;
                while (dl2.DownloadedBytes == 0 && !dl2.IsDone && Time.realtimeSinceStartup < deadline)
                    await UniTask.Yield();

                dl2.Pause();
                await UniTask.Delay(150);

                Assert.IsTrue(dl2.IsPaused);
                Assert.IsFalse(File.Exists(tempPkg2), "方案 A 暂停后应立刻中止并丢弃未完成包的临时文件。");
                Assert.AreEqual(0UL, dl2.DownloadedBytes, "方案 A 暂停丢弃未完成包后，该包进度应重置为 0。");

                // Resume 后从 0 重新完整流式下载成功
                dl2.Resume();
                await dl2;
                Assert.IsTrue(dl2.IsSucceed, dl2.Error);

                using (RawAssetHandle h2 = VirtualFileSystem.LoadRawFile("Data/P2"))
                {
                    Assert.IsTrue(h2.IsSucceed, h2.Error);
                    CollectionAssert.AreEqual(pkg2, h2.ReadAllBytes());
                }
            }
        });

        [UnityTest]
        public IEnumerator SharedDependencyPause_StrategyX_OtherUpstreamKeepsDownloadingUntilAllPause() => UniTask.ToCoroutine(async () =>
        {
            byte[] sharedBytes = CreateDeterministicBytes(48 * 1024, 99);
            WriteRemoteRelease(remoteDir, "1.0.0", new[] { ("pkg_shared", "Data/Shared", "guid_s", sharedBytes) });

            using (var server = new LocalVfsHttpTestServer(remoteDir) { SupportRange = true, PerChunkDelayMs = 45 })
            {
                var remote = new HttpRemoteFileSource(server.BaseUrl, chunkSizeBytes: 16 * 1024, maxRetries: 1);
                await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Online, RemoteFileSource = remote });

                // 上游 A（预下载句柄）与上游 B（LoadRawFileAsync 急用加载）同时依赖同一个 pkg_shared
                VFSDownloadHandle upstreamA = VirtualFileSystem.CreateDownload("Data/Shared");
                upstreamA.Start();
                AsyncRawAssetHandle upstreamB = VirtualFileSystem.LoadRawFileAsync("Data/Shared");

                await UniTask.Yield();
                // 暂停上游 A：因为上游 B 仍在消费 pkg_shared（ConsumerCount == 1），底层下载必须继续为 B 完成！
                upstreamA.Pause();
                Assert.IsTrue(upstreamA.IsPaused);

                await upstreamB;
                Assert.IsTrue(upstreamB.IsSucceed, $"策略 X：仅上游 A 暂停时，另一上游 B 必须正常完成: {upstreamB.Error}");
                CollectionAssert.AreEqual(sharedBytes, upstreamB.ReadAllBytes());
                upstreamB.Dispose();

                // 恢复上游 A：pkg_shared 已被 B 下完，A 直接复用本地秒完成
                upstreamA.Resume();
                await upstreamA;
                Assert.IsTrue(upstreamA.IsSucceed, upstreamA.Error);
            }
        });

        [UnityTest]
        public IEnumerator CacheMaintenance_Size_ClearUnused_AndClearAllSkipsLockedOpenRawFile() => UniTask.ToCoroutine(async () =>
        {
            byte[] rawBytes = CreateDeterministicBytes(20 * 1024, 88);
            VFSManifest manifest = WriteLocalPackageSet(persistentDir, "1.0.0", new[] { ("pkg_live", "Data/Live", "guid_live", rawBytes) });
            WriteLocalPackageSet(buildInDir, "1.0.0", new[] { ("pkg_live", "Data/Live", "guid_live", rawBytes) });

            string garbagePath = Path.Combine(persistentDir, VFSPaths.PackagesFolderName, "garbage_11111111111111111111111111111111.pkg");
            File.WriteAllBytes(garbagePath, new byte[4096]);
            string obsoleteManifestDir = VFSPaths.GetPersistentManifestDirectory("0.9.0");
            Directory.CreateDirectory(obsoleteManifestDir);
            File.WriteAllBytes(Path.Combine(obsoleteManifestDir, VFSPaths.ManifestBinaryFileName), new byte[128]);

            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);

            ulong sizeBefore = VirtualFileSystem.GetPersistentCacheSizeBytes();
            Assert.GreaterOrEqual(sizeBefore, (ulong)rawBytes.Length + 4096UL);

            // 1. ClearUnusedCacheAsync 应清理不在清单内的垃圾包与旧版清单目录，保留当前生效包与清单
            await VirtualFileSystem.ClearUnusedCacheAsync();
            Assert.IsFalse(File.Exists(garbagePath), "ClearUnusedCacheAsync 应删除废弃缓存文件。");
            Assert.IsFalse(Directory.Exists(obsoleteManifestDir), "ClearUnusedCacheAsync 应删除废弃的旧版清单目录。");
            Assert.IsTrue(File.Exists(VFSPaths.GetPersistentManifestBinaryPath("1.0.0")));
            string livePersistentPath = Path.Combine(persistentDir, VFSPaths.PackagesFolderName, manifest.Packages[0].FileName);
            Assert.IsTrue(File.Exists(livePersistentPath));

            // 2. 持有 RawAssetHandle 并打开文件流期间调用 ClearAllCacheAsync，必须安全跳过正被占用的包文件
            using (RawAssetHandle handle = VirtualFileSystem.LoadRawFile("Data/Live"))
            using (Stream openStream = handle.OpenRead())
            {
                Assert.IsTrue(handle.IsSucceed);
                Assert.IsNotNull(openStream);
                await VirtualFileSystem.ClearAllCacheAsync();
                Assert.IsTrue(File.Exists(livePersistentPath), "正被句柄持有的持久化文件不应被 ClearAllCacheAsync 删除。");
            }

            // 3. 释放句柄后调用 ClearAllCacheAsync，持久化包与清单应被彻底清空
            await VirtualFileSystem.ClearAllCacheAsync();
            Assert.IsFalse(File.Exists(livePersistentPath), "句柄释放后 ClearAllCacheAsync 应清空持久化缓存包。");
        });

        [UnityTest]
        public IEnumerator Standalone_AppVersionMismatchFallsBack_AndSameAppVersionAllowsOfflineRollback() => UniTask.ToCoroutine(async () =>
        {
            VFSPaths.TestAppVersionOverride = "1.0.2"; // 原样保留业务底座版本 "1.0.2"
            byte[] buildInBytes = CreateDeterministicBytes(8 * 1024, 11);
            byte[] olderRollbackBytes = CreateDeterministicBytes(8 * 1024, 22);
            byte[] higherAppBytes = CreateDeterministicBytes(8 * 1024, 33);

            // 随包为底座 1.0.2、较晚构建时间戳的 res_5
            WriteLocalPackageSet(buildInDir, "res_5", new[] { ("pkg_a", "Data/A", "guid_a", buildInBytes) }, appVersion: "1.0.2", timestampUtc: 1766200000L);

            // 1. 持久化目录放入不兼容底座 2.0.0 的清单 -> 必须拦截并安全回退随包 res_5，且不删除持久化文件
            WriteLocalPackageSet(persistentDir, "res_9", new[] { ("pkg_a", "Data/A", "guid_a", higherAppBytes) }, appVersion: "2.0.0", timestampUtc: 1766300000L);
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            Assert.AreEqual("res_5", VirtualFileSystem.CurrentManifestVersion, "不匹配底座的持久化清单必须被拦截并回退随包。");
            using (RawAssetHandle h1 = VirtualFileSystem.LoadRawFile("Data/A"))
                CollectionAssert.AreEqual(buildInBytes, h1.ReadAllBytes());
            Assert.IsTrue(File.Exists(VFSPaths.GetPersistentManifestBinaryPath("res_9")), "回退时绝不删除持久化文件。");
            VirtualFileSystem.Shutdown();

            // 2. 持久化目录共存同底座 1.0.2 的 res_2 与 res_6 -> 仅修改 version.txt 即可立刻回退与前进
            byte[] forwardBytes = CreateDeterministicBytes(8 * 1024, 44);
            WriteLocalPackageSet(persistentDir, "res_2", new[] { ("pkg_a", "Data/A", "guid_a", olderRollbackBytes) }, appVersion: "1.0.2", timestampUtc: 1766100000L);
            WriteLocalPackageSet(persistentDir, "res_6", new[] { ("pkg_a", "Data/A", "guid_a", forwardBytes) }, appVersion: "1.0.2", timestampUtc: 1766250000L);

            // 指向 res_2（立刻回退）
            File.WriteAllText(VFSPaths.PersistentVersionFilePath, "res_2", new UTF8Encoding(false));
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            Assert.AreEqual("res_2", VirtualFileSystem.CurrentManifestVersion, "同底座下修改 version.txt 应支持立刻回退旧版。");
            using (RawAssetHandle h2 = VirtualFileSystem.LoadRawFile("Data/A"))
                CollectionAssert.AreEqual(olderRollbackBytes, h2.ReadAllBytes());
            VirtualFileSystem.Shutdown();

            // 指向 res_6（立刻前进）
            File.WriteAllText(VFSPaths.PersistentVersionFilePath, "res_6", new UTF8Encoding(false));
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            Assert.AreEqual("res_6", VirtualFileSystem.CurrentManifestVersion, "同底座下修改 version.txt 应支持立刻前进新版。");
            using (RawAssetHandle h3 = VirtualFileSystem.LoadRawFile("Data/A"))
                CollectionAssert.AreEqual(forwardBytes, h3.ReadAllBytes());
        });

        // =====================================================================
        // 测试辅助方法与内置本地真实 HTTP 测试服务器（支持 206 Range & 200 非 Range 切换）
        // =====================================================================

        private static byte[] CreateDeterministicBytes(int length, byte seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)((i * 31 + seed) & 0xFF);
            return data;
        }

        private static VFSManifest BuildManifest(
            string version,
            IEnumerable<(string pkgName, string vfsPath, string guid, byte[] data)> items,
            string appVersion = null,
            long timestampUtc = 1700000000L)
        {
            var pkgs = new List<VFSPackageInfo>();
            var assets = new List<VFSAssetInfo>();
            foreach ((string pkgName, string vfsPath, string guid, byte[] data) item in items)
            {
                string md5 = VFSUtility.ComputeMd5Hex(item.data);
                pkgs.Add(new VFSPackageInfo(item.pkgName, VFSPackageType.RawFile, md5, (ulong)item.data.Length, false, Array.Empty<string>()));
                assets.Add(new VFSAssetInfo(item.vfsPath, item.guid, $"Assets/{item.pkgName}.bin", VFSAssetKind.RawFile, item.pkgName));
            }
            return new VFSManifest(version, timestampUtc, pkgs, assets, appVersion);
        }

        private static VFSManifest WriteLocalPackageSet(
            string rootDir,
            string version,
            IEnumerable<(string pkgName, string vfsPath, string guid, byte[] data)> items,
            string appVersion = null,
            long timestampUtc = 1700000000L)
        {
            List<(string pkgName, string vfsPath, string guid, byte[] data)> list = items.ToList();
            VFSManifest manifest = BuildManifest(version, list, appVersion, timestampUtc);
            WriteManifestFiles(rootDir, manifest);
            for (int i = 0; i < list.Count; i++)
                WritePackageFile(rootDir, manifest.Packages[i], list[i].data);
            return manifest;
        }

        private static VFSManifest WriteRemoteRelease(string remoteRoot, string version, IEnumerable<(string pkgName, string vfsPath, string guid, byte[] data)> items)
        {
            List<(string pkgName, string vfsPath, string guid, byte[] data)> list = items.ToList();
            VFSManifest manifest = BuildManifest(version, list);
            byte[] bin = manifest.ToBinary();
            string hash = VFSUtility.ComputeMd5Hex(bin);

            Directory.CreateDirectory(remoteRoot);
            File.WriteAllText(Path.Combine(remoteRoot, VFSPaths.RemoteVersionFileName), version, new UTF8Encoding(false));

            string verDir = Path.Combine(remoteRoot, VFSPaths.ManifestFolderName, version);
            Directory.CreateDirectory(verDir);
            File.WriteAllBytes(Path.Combine(verDir, VFSPaths.ManifestBinaryFileName), bin);
            File.WriteAllText(Path.Combine(verDir, VFSPaths.ManifestHashFileName), hash, new UTF8Encoding(false));

            for (int i = 0; i < list.Count; i++)
                WritePackageFile(remoteRoot, manifest.Packages[i], list[i].data);

            return manifest;
        }

        private static void WriteManifestFiles(string rootDir, VFSManifest manifest)
        {
            string manifestDir = Path.Combine(rootDir, VFSPaths.ManifestFolderName, manifest.Version);
            Directory.CreateDirectory(manifestDir);
            byte[] bin = manifest.ToBinary();
            File.WriteAllBytes(Path.Combine(manifestDir, VFSPaths.ManifestBinaryFileName), bin);
            File.WriteAllText(Path.Combine(manifestDir, VFSPaths.ManifestHashFileName), VFSUtility.ComputeMd5Hex(bin), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(rootDir, VFSPaths.VersionFileName), manifest.Version, new UTF8Encoding(false));
        }

        private static void WritePackageFile(string rootDir, VFSPackageInfo pkg, byte[] bytes)
        {
            string pkgDir = Path.Combine(rootDir, VFSPaths.PackagesFolderName);
            Directory.CreateDirectory(pkgDir);
            File.WriteAllBytes(Path.Combine(pkgDir, pkg.FileName), bytes);
        }

        private sealed class LocalVfsHttpTestServer : IDisposable
        {
            private readonly HttpListener listener;
            private readonly string rootDir;
            private readonly CancellationTokenSource cts = new CancellationTokenSource();
            private readonly object logLock = new object();
            private readonly List<string> requestedRanges = new List<string>();
            private int totalRequests;
            private int range206Count;

            public string BaseUrl { get; }
            public bool SupportRange { get; set; } = true;
            public bool SimulateOffline { get; set; }
            public int PerChunkDelayMs { get; set; }
            public int TotalRequests => Volatile.Read(ref totalRequests);
            public int Range206Count => Volatile.Read(ref range206Count);

            public LocalVfsHttpTestServer(string rootDir)
            {
                this.rootDir = rootDir;
                int port = GetFreeLoopbackPort();
                BaseUrl = $"http://127.0.0.1:{port}";

                listener = new HttpListener();
                listener.Prefixes.Add(BaseUrl + "/");
                listener.Start();
                Task.Run(AcceptLoopAsync);
            }

            public string GetRequestedRangeAt(int index)
            {
                lock (logLock)
                {
                    return index >= 0 && index < requestedRanges.Count ? requestedRanges[index] : string.Empty;
                }
            }

            private async Task AcceptLoopAsync()
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(() => HandleRequestAsync(ctx));
                }
            }

            private async Task HandleRequestAsync(HttpListenerContext ctx)
            {
                Interlocked.Increment(ref totalRequests);
                HttpListenerResponse resp = ctx.Response;
                try
                {
                    if (SimulateOffline)
                    {
                        resp.StatusCode = 503;
                        resp.Close();
                        return;
                    }

                    string rel = Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath).TrimStart('/');
                    string fullPath = Path.Combine(rootDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(fullPath))
                    {
                        resp.StatusCode = 404;
                        resp.Close();
                        return;
                    }

                    byte[] fileBytes = File.ReadAllBytes(fullPath);
                    string rangeHeader = ctx.Request.Headers["Range"];

                    if (SupportRange && !string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        lock (logLock)
                            requestedRanges.Add(rangeHeader);

                        string[] parts = rangeHeader.Substring("bytes=".Length).Split('-');
                        long start = long.Parse(parts[0]);
                        long end = string.IsNullOrEmpty(parts[1]) ? fileBytes.Length - 1 : Math.Min(long.Parse(parts[1]), fileBytes.Length - 1);
                        int len = (int)(end - start + 1);

                        if (PerChunkDelayMs > 0)
                            await Task.Delay(PerChunkDelayMs, cts.Token);

                        Interlocked.Increment(ref range206Count);
                        resp.StatusCode = 206;
                        resp.ContentLength64 = len;
                        resp.Headers["Content-Range"] = $"bytes {start}-{end}/{fileBytes.Length}";
                        await resp.OutputStream.WriteAsync(fileBytes, (int)start, len, cts.Token);
                        resp.Close();
                        return;
                    }

                    // HTTP 200 整包响应（支持模拟慢速分片流式下发，便于测试方案 A 中途 Pause）
                    resp.StatusCode = 200;
                    resp.ContentLength64 = fileBytes.Length;
                    int offset = 0;
                    const int slice = 8 * 1024;
                    while (offset < fileBytes.Length)
                    {
                        int count = Math.Min(slice, fileBytes.Length - offset);
                        await resp.OutputStream.WriteAsync(fileBytes, offset, count, cts.Token);
                        await resp.OutputStream.FlushAsync(cts.Token);
                        offset += count;
                        if (PerChunkDelayMs > 0 && offset < fileBytes.Length)
                            await Task.Delay(PerChunkDelayMs, cts.Token);
                    }
                    resp.Close();
                }
                catch
                {
                    try { resp.Abort(); } catch { }
                }
            }

            public void Dispose()
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { listener.Close(); } catch { }
                cts.Dispose();
            }

            private static int GetFreeLoopbackPort()
            {
                var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                tcp.Stop();
                return port;
            }
        }
    }
}
