using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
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
    /// VFS v1.2.0 配置化无参启动、幂等初始化、并发重入拦截、Editor 模拟后端隔离与“离线 → 弱联网 → 离线”端到端回归测试。
    /// </summary>
    public sealed class VFSBootConfigAndIdempotentPlayModeTests
    {
        private string tempRoot;
        private string buildInDir;
        private string persistentDir;
        private string remoteRootDir;
        private string bootConfigPath;
        private Func<IVFSBackend> originalEditorBackendFactory;

        [SetUp]
        public void SetUp()
        {
            VirtualFileSystem.Shutdown();
            originalEditorBackendFactory = VirtualFileSystem.EditorBackendFactory;

            tempRoot = Path.Combine(Path.GetTempPath(), "NovaVFS_BootCfgTest_" + Guid.NewGuid().ToString("N"));
            buildInDir = Path.Combine(tempRoot, "StreamingAssets", "Nova", VFSPaths.PlatformFolderName);
            persistentDir = Path.Combine(tempRoot, "AssetFiles");
            remoteRootDir = Path.Combine(tempRoot, "RemoteServer");
            bootConfigPath = Path.Combine(tempRoot, "StreamingAssets", "Nova", VFSPaths.BootConfigFileName);

            Directory.CreateDirectory(buildInDir);
            Directory.CreateDirectory(persistentDir);
            Directory.CreateDirectory(remoteRootDir);

            // 默认走真实 RuntimeBundleBackend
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
        public IEnumerator ParameterlessInit_IdempotentSecondCallLogsWarningAndKeepsBackend() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_cfg", "Data/Config", "guid_cfg", Encoding.UTF8.GetBytes("v1_content"))
            });
            WriteBootConfig(VFSBootConfig.CreateDefault());

            await VirtualFileSystem.InitAsync();
            Assert.IsTrue(VirtualFileSystem.IsInitialized);
            Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);

            // 第二次重复调用无参 InitAsync：应打印 Warning 并安全返回，不抛异常、不重新读配置
            File.Delete(bootConfigPath); // 即使此时删掉配置文件，已初始化后直接忽略也不会触发读盘报错
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("重复调用 InitAsync 已安全忽略"));
            await VirtualFileSystem.InitAsync();

            Assert.IsTrue(VirtualFileSystem.IsInitialized);
            Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);
            using (RawAssetHandle h = VirtualFileSystem.LoadRawFile("Data/Config"))
            {
                Assert.IsTrue(h.IsSucceed);
                Assert.AreEqual("v1_content", h.ReadAllText());
            }
        });

        [UnityTest]
        public IEnumerator ParameterlessInit_ConcurrentReentry_ThrowsInvalidOperationException() => UniTask.ToCoroutine(async () =>
        {
            var gate = new UniTaskCompletionSource();
            var blockingRemote = new BlockingRemoteSource(gate.Task);

            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_cfg", "Data/Config", "guid_cfg", Encoding.UTF8.GetBytes("v1"))
            });

            UniTask firstInit = VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Online,
                RemoteFileSource = blockingRemote
            });

            await UniTask.Yield();

            bool threw = false;
            try
            {
                await VirtualFileSystem.InitAsync();
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                StringAssert.Contains("并发重复调用", ex.Message);
            }
            Assert.IsTrue(threw, "初始化进行中并发调用 InitAsync 必须立即抛出 InvalidOperationException。");

            // 取消第一次阻塞初始化，确保状态机干净复位
            VirtualFileSystem.Shutdown();
            gate.TrySetCanceled();
            try
            {
                await firstInit;
            }
            catch (OperationCanceledException)
            {
            }
        });

        [UnityTest]
        public IEnumerator ParameterlessInit_MissingConfigOnRuntimeBackend_ThrowsFileNotFoundException() => UniTask.ToCoroutine(async () =>
        {
            Assert.IsFalse(File.Exists(bootConfigPath));

            bool threw = false;
            try
            {
                await VirtualFileSystem.InitAsync();
            }
            catch (FileNotFoundException ex)
            {
                threw = true;
                StringAssert.Contains(bootConfigPath, ex.Message);
            }

            Assert.IsTrue(threw, "真实后端缺少 vfs_config.xml 时必须直接抛出 FileNotFoundException。");
            Assert.IsFalse(VirtualFileSystem.IsInitialized);
        });

        [UnityTest]
        public IEnumerator ParameterlessInit_InvalidConfigOnRuntimeBackend_FailsLoudWithoutFallback() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_cfg", "Data/Config", "guid_cfg", Encoding.UTF8.GetBytes("v1"))
            });

            // 写入拼错的 PlayMode，绝不允许静默回退 Standalone
            File.WriteAllText(
                bootConfigPath,
                "<VFSConfig><Boot><PlayMode>WeakOnlie</PlayMode></Boot></VFSConfig>",
                new UTF8Encoding(true)); // 同时测试带 BOM 也能正确走到内容校验并报错

            bool threw = false;
            try
            {
                await VirtualFileSystem.InitAsync();
            }
            catch (InvalidDataException ex)
            {
                threw = true;
                StringAssert.Contains(bootConfigPath, ex.Message);
                StringAssert.Contains("WeakOnlie", ex.Message);
            }

            Assert.IsTrue(threw, "配置文件非法时必须显式报错，禁止静默回退 Standalone。");
            Assert.IsFalse(VirtualFileSystem.IsInitialized);
        });

        [UnityTest]
        public IEnumerator ParameterlessInit_EditorSimulationBackend_SucceedsWithoutBootConfigFile() => UniTask.ToCoroutine(async () =>
        {
            Assert.IsNotNull(VirtualFileSystem.EditorSimulationBackendFactory, "Editor 环境下应已注册模拟后端工厂。");
            Assert.IsFalse(File.Exists(bootConfigPath));

            VirtualFileSystem.EditorBackendFactory = VirtualFileSystem.EditorSimulationBackendFactory;
            await VirtualFileSystem.InitAsync();

            Assert.IsTrue(VirtualFileSystem.IsInitialized);
            Assert.AreEqual("EditorAssetDatabase", VirtualFileSystem.CaptureDiagnosticsSnapshot().BackendName);
        });

        [UnityTest]
        public IEnumerator ParameterlessInit_AppliesRuntimeDefaultsFromXml_AndAllowsRuntimeOverride() => UniTask.ToCoroutine(async () =>
        {
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_cfg", "Data/Config", "guid_cfg", Encoding.UTF8.GetBytes("v1"))
            });

            var cfg = new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone,
                LogLoadErrors = true,
                IdleUnloadDelaySeconds = 12.5f,
                EnableRuntimeMonitor = true
            };
            // 故意以带 UTF-8 BOM 写入，验证记事本手工修改场景
            File.WriteAllText(bootConfigPath, cfg.ToXmlString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            await VirtualFileSystem.InitAsync();

            Assert.IsTrue(VirtualFileSystem.LogLoadErrors);
            Assert.AreEqual(12.5f, VirtualFileSystem.IdleUnloadDelaySeconds, 0.001f);
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded, "EnableRuntimeMonitor=true 启动后默认显示顶部悬浮条，不直接遮挡全屏。");

            // 业务层运行期动态覆盖全部 B 类参数
            VirtualFileSystem.LogLoadErrors = false;
            VirtualFileSystem.IdleUnloadDelaySeconds = 0f;
            VFSRuntimeMonitor.Show();
            Assert.IsTrue(VFSRuntimeMonitor.IsExpanded);
            VFSRuntimeMonitor.Hide();
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);
            VFSRuntimeMonitor.SetEnabled(false);

            Assert.IsFalse(VirtualFileSystem.LogLoadErrors);
            Assert.AreEqual(0f, VirtualFileSystem.IdleUnloadDelaySeconds, 0.001f);
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled);
        });

        [UnityTest]
        public IEnumerator EndToEnd_Standalone_To_WeakOnlineHttp_BackTo_StandaloneOffline() => UniTask.ToCoroutine(async () =>
        {
            // 1. 随包目录放置 v1.0.0，并以 Standalone 配置无参启动
            byte[] v1Data = Encoding.UTF8.GetBytes("payload_version_1");
            WriteLocalPackageSet(buildInDir, "1.0.0", new[]
            {
                ("pkg_main", "Data/Payload", "guid_payload", v1Data)
            });

            WriteBootConfig(new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone
            });

            await VirtualFileSystem.InitAsync();
            Assert.AreEqual(VFSPlayMode.Standalone, VirtualFileSystem.CurrentPlayMode);
            Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);
            using (RawAssetHandle h1 = VirtualFileSystem.LoadRawFile("Data/Payload"))
            {
                Assert.IsTrue(h1.IsSucceed);
                Assert.AreEqual("payload_version_1", h1.ReadAllText());
            }
            VirtualFileSystem.Shutdown();

            // 2. 在本地 HTTP 目录按 {Platform}/{AppVersion} 结构部署 v2.0.0 补丁
            byte[] v2Data = Encoding.UTF8.GetBytes("payload_version_2_hotfixed");
            string remoteAppDir = Path.Combine(
                remoteRootDir,
                VFSPaths.PlatformFolderName,
                VFSPaths.CurrentAppVersion);
            WriteLocalPackageSet(remoteAppDir, "2.0.0", new[]
            {
                ("pkg_main", "Data/Payload", "guid_payload", v2Data)
            });

            using (var httpServer = new SimpleStaticHttpServer(remoteRootDir))
            {
                // 不改任何代码，仅修改随包 vfs_config.xml 为 WeakOnline + 填入本地 HTTP 根地址
                WriteBootConfig(new VFSBootConfig
                {
                    PlayMode = VFSPlayMode.WeakOnline,
                    RemoteBaseUrl = httpServer.BaseUrl,
                    AppendPlatformAndAppVersion = true,
                    MaxConcurrentDownloads = 4
                });

                bool callbackInvoked = false;
                int pendingCountSeen = 0;
                ulong totalBytesSeen = 0UL;

                await VirtualFileSystem.InitAsync(async dl =>
                {
                    callbackInvoked = true;
                    pendingCountSeen = dl.PendingPackageCount;
                    totalBytesSeen = dl.TotalBytes;
                    dl.Start();
                    await dl;
                });

                Assert.IsTrue(callbackInvoked, "WeakOnline 检测到新补丁时应触发 onWeakOnlineUpdateAsync 回调。");
                Assert.AreEqual(1, pendingCountSeen);
                Assert.AreEqual((ulong)v2Data.Length, totalBytesSeen);
                Assert.AreEqual(VFSPlayMode.WeakOnline, VirtualFileSystem.CurrentPlayMode);
                Assert.IsFalse(VirtualFileSystem.IsFallbackOffline);
                Assert.AreEqual("2.0.0", VirtualFileSystem.CurrentManifestVersion);
                Assert.AreEqual("2.0.0", File.ReadAllText(VFSPaths.PersistentVersionFilePath, Encoding.UTF8).Trim());

                using (RawAssetHandle h2 = VirtualFileSystem.LoadRawFile("Data/Payload"))
                {
                    Assert.IsTrue(h2.IsSucceed);
                    Assert.AreEqual("payload_version_2_hotfixed", h2.ReadAllText());
                }

                VirtualFileSystem.Shutdown();
            }

            // 3. 关闭 HTTP 服务，仅把 vfs_config.xml 改回 Standalone，重启后纯离线加载到最新 v2.0.0
            WriteBootConfig(new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone
            });

            await VirtualFileSystem.InitAsync();
            Assert.AreEqual(VFSPlayMode.Standalone, VirtualFileSystem.CurrentPlayMode);
            Assert.AreEqual("2.0.0", VirtualFileSystem.CurrentManifestVersion);
            using (RawAssetHandle h3 = VirtualFileSystem.LoadRawFile("Data/Payload"))
            {
                Assert.IsTrue(h3.IsSucceed);
                Assert.AreEqual("payload_version_2_hotfixed", h3.ReadAllText());
            }
        });

        // =====================================================================
        // 测试辅助夹具
        // =====================================================================

        private void WriteBootConfig(VFSBootConfig config)
        {
            string dir = Path.GetDirectoryName(bootConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(bootConfigPath, config.ToXmlString(), new UTF8Encoding(false));
        }

        private static void WriteLocalPackageSet(
            string rootDir,
            string resVersion,
            (string pkgName, string vfsPath, string guid, byte[] data)[] items)
        {
            var packages = new List<VFSPackageInfo>(items.Length);
            var assets = new List<VFSAssetInfo>(items.Length);

            Directory.CreateDirectory(Path.Combine(rootDir, VFSPaths.PackagesFolderName));
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                string md5 = VFSUtility.ComputeMd5Hex(item.data);
                var pkg = new VFSPackageInfo(item.pkgName, VFSPackageType.RawFile, md5, (ulong)item.data.Length, false, Array.Empty<string>());
                packages.Add(pkg);
                assets.Add(new VFSAssetInfo(item.vfsPath, item.guid, $"Assets/Test/{item.pkgName}.bin", VFSAssetKind.RawFile, item.pkgName));
                File.WriteAllBytes(Path.Combine(rootDir, VFSPaths.PackagesFolderName, pkg.FileName), item.data);
            }

            var manifest = new VFSManifest(resVersion, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), packages, assets, VFSPaths.CurrentAppVersion);
            byte[] bin = manifest.ToBinary();
            string hash = VFSUtility.ComputeMd5Hex(bin);

            string manifestDir = Path.Combine(rootDir, VFSPaths.ManifestFolderName, resVersion);
            Directory.CreateDirectory(manifestDir);
            File.WriteAllBytes(Path.Combine(manifestDir, VFSPaths.ManifestBinaryFileName), bin);
            File.WriteAllText(Path.Combine(manifestDir, VFSPaths.ManifestHashFileName), hash, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(rootDir, VFSPaths.VersionFileName), resVersion, new UTF8Encoding(false));
        }

        private sealed class BlockingRemoteSource : IRemoteFileSource
        {
            private readonly UniTask blockingTask;

            public bool SupportsRangeResume => false;

            public BlockingRemoteSource(UniTask blockingTask)
            {
                this.blockingTask = blockingTask;
            }

            public async UniTask<string> GetRemoteVersionAsync(CancellationToken ct = default)
            {
                await blockingTask.AttachExternalCancellation(ct);
                return "1.0.0";
            }

            public UniTask<string> GetManifestHashAsync(VFSVersion version, CancellationToken ct = default) =>
                UniTask.FromResult(string.Empty);

            public UniTask<byte[]> DownloadManifestAsync(VFSVersion version, CancellationToken ct = default) =>
                UniTask.FromResult(Array.Empty<byte>());

            public UniTask DownloadPackageAsync(VFSPackageInfo package, string tempSavePath, IProgress<ulong> downloadedBytesProgress = null, CancellationToken ct = default) =>
                UniTask.CompletedTask;
        }

        private sealed class SimpleStaticHttpServer : IDisposable
        {
            private readonly HttpListener listener;
            private readonly string rootDir;
            private readonly CancellationTokenSource cts = new CancellationTokenSource();

            public string BaseUrl { get; }

            public SimpleStaticHttpServer(string rootDir)
            {
                this.rootDir = Path.GetFullPath(rootDir);
                int port = GetFreeTcpPort();
                BaseUrl = $"http://127.0.0.1:{port}";
                listener = new HttpListener();
                listener.Prefixes.Add(BaseUrl + "/");
                listener.Start();
                Task.Run(ServeLoopAsync);
            }

            private async Task ServeLoopAsync()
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

                    try
                    {
                        string rel = Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath.TrimStart('/'));
                        string filePath = Path.GetFullPath(Path.Combine(rootDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!filePath.StartsWith(rootDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                            continue;
                        }

                        byte[] data = File.ReadAllBytes(filePath);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = data.Length;
                        ctx.Response.OutputStream.Write(data, 0, data.Length);
                        ctx.Response.Close();
                    }
                    catch
                    {
                        try { ctx.Response.Close(); } catch { }
                    }
                }
            }

            private static int GetFreeTcpPort()
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                int port = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return port;
            }

            public void Dispose()
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { listener.Close(); } catch { }
                cts.Dispose();
            }
        }
    }
}
