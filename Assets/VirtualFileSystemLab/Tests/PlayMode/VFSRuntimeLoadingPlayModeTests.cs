using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace Nova.VFS.Tests.PlayMode
{
    /// <summary>
    /// 第二阶段运行时核心加载与生命周期 PlayMode 回归套件：
    /// 进入 PlayMode 前由 VFSPlayModeBuildSetup 自动通过真实 SBP 打出隔离测试包；
    /// 核心功能断言全部复用 VFSValidationCases（与独立真机 Player 完全同路径），
    /// 同时补充 Editor/PlayMode 专属验证（LogAssert、监控面板开关、常驻 Shader 手动预热、Editor 模拟后端一致性）。
    /// </summary>
    [PrebuildSetup("Nova.VFS.Tests.EditMode.VFSPlayModeBuildSetup")]
    [PostBuildCleanup("Nova.VFS.Tests.EditMode.VFSPlayModeBuildSetup")]
    public sealed class VFSRuntimeLoadingPlayModeTests
    {
        private const string SessionBuildDirKey = "Nova.VFS.PlayModeFixtureBuildDir";

        private string buildInDir;
        private string tempPersistentDir;
        private Func<IVFSBackend> originalEditorBackendFactory;
        private Func<IFileStorage> originalCustomStorageFactory;

        [SetUp]
        public void SetUp()
        {
            VirtualFileSystem.Shutdown();
            originalEditorBackendFactory = VirtualFileSystem.EditorBackendFactory;
            originalCustomStorageFactory = VirtualFileSystem.CustomStorageFactory;

#if UNITY_EDITOR
            buildInDir = UnityEditor.SessionState.GetString(SessionBuildDirKey, string.Empty);
#endif
            Assert.IsFalse(string.IsNullOrEmpty(buildInDir) || !Directory.Exists(buildInDir),
                $"未找到 VFSPlayModeBuildSetup 生成的隔离 SBP 构建目录: '{buildInDir}'");

            tempPersistentDir = Path.Combine(Path.GetTempPath(), "NovaVFS_PlayModePersist_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempPersistentDir);

            // 默认强制走真实 RuntimeBundleBackend，且全部路径隔离在临时目录内
            VirtualFileSystem.EditorBackendFactory = null;
            VFSPaths.TestBuildInRootOverride = buildInDir;
            VFSPaths.TestPersistentRootOverride = tempPersistentDir;
        }

        [TearDown]
        public void TearDown()
        {
            VirtualFileSystem.Shutdown();
            VirtualFileSystem.EditorBackendFactory = originalEditorBackendFactory;
            VirtualFileSystem.CustomStorageFactory = originalCustomStorageFactory;
            VFSPaths.TestBuildInRootOverride = null;
            VFSPaths.TestPersistentRootOverride = null;

            try
            {
                if (!string.IsNullOrEmpty(tempPersistentDir) && Directory.Exists(tempPersistentDir))
                    Directory.Delete(tempPersistentDir, recursive: true);
            }
            catch
            {
            }
        }

        [UnityTest]
        public IEnumerator Init_Queries_PrefixListing_AndSilentVsLoggedFailure() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Standalone,
                LogLoadErrors = false
            });

            Assert.AreEqual(VFSPlayMode.Standalone, VirtualFileSystem.CurrentPlayMode);
            Assert.AreEqual("1.0.0", VirtualFileSystem.CurrentManifestVersion);

            // 共享查询与前缀枚举断言（与真机 Player 完全同路径）
            VFSValidationCases.CheckQueriesAndPrefix();

            // 1. 默认静默返回 Failed 句柄（不打 Error 日志）
            using (AssetHandle<GameObject> missingSilent = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/NoSuchAsset"))
            {
                Assert.IsTrue(missingSilent.IsDone);
                Assert.IsFalse(missingSilent.IsSucceed);
                Assert.AreEqual(VFSStatus.Failed, missingSilent.Status);
                Assert.IsNotEmpty(missingSilent.Error);
            }

            // 2. 开启 LogLoadErrors 后，失败自动输出 Error 日志
            VirtualFileSystem.LogLoadErrors = true;
            LogAssert.Expect(LogType.Error, new Regex(@"\[VFS\] 未找到 VFS 路径对应的资源"));
            using (AssetHandle<GameObject> missingLogged = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/NoSuchAsset2"))
            {
                Assert.IsFalse(missingLogged.IsSucceed);
            }

            // 3. 运行时监控面板默认关闭（防正式包默认展示顶部悬浮条）
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled, "未开启 EnableRuntimeMonitor 时默认不应激活监控。");
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);
            VirtualFileSystem.Shutdown();

            // 4. 开启 EnableRuntimeMonitor 后允许展示顶部悬浮标题条与展开/收起，Shutdown 自动销毁
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Standalone,
                EnableRuntimeMonitor = true
            });
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible, "开启监控功能后初始应为顶部悬浮标题条收起态，点击标题条或 Show() 才展开大窗。");
            VFSRuntimeMonitor.Show();
            Assert.IsTrue(VFSRuntimeMonitor.IsVisible);
            VFSRuntimeMonitor.Hide();
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            VFSRuntimeMonitor.SetEnabled(false);
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled);
        });

        [UnityTest]
        public IEnumerator ResidentPackages_ManualShaderPreload_AndNonPinkCustomShader() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Standalone,
                AutoLoadResidentShaders = false,
                WarmUpShaderVariants = true
            });

            VFSRuntimeSnapshot before = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsFalse(
                before.Packages.Any(p => string.Equals(p.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase)),
                "关闭 AutoLoadResidentShaders 时，InitAsync 不应自动加载自定义 Shader 常驻包。");

            // 手动预加载常驻 Shader 包
            await VirtualFileSystem.PreloadResidentShadersAsync(warmUpVariants: true);

            VFSRuntimeSnapshot afterPreload = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            VFSPackageSnapshot shaderSnap = afterPreload.Packages.FirstOrDefault(
                p => string.Equals(p.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(shaderSnap.IsResident);
            Assert.GreaterOrEqual(shaderSnap.RefCount, 1);

            // 复用共享 Prefab/显式链/真环/非粉 Shader 断言
            await VFSValidationCases.CheckPrefabsChainCycleAndShadersAsync();

            // 释放并卸载无引用包后，常驻 Shader 包必须依然保留
            await VirtualFileSystem.UnloadUnusedAsync();
            VFSRuntimeSnapshot afterUnload = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsTrue(afterUnload.Packages.Any(
                p => string.Equals(p.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase)));
        });

        [UnityTest]
        public IEnumerator MainAsset_SyncAndAsync_MultiPathZeroRedundancy_AndTrueCycle() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckMultiPathCoinAsync();
            await VFSValidationCases.CheckPrefabsChainCycleAndShadersAsync();
        });

        [UnityTest]
        public IEnumerator SubAsset_SingleAndAll_SyncAndAsync_WithTryGet() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckSubAssetsSingleAndAllAsync();
        });

        [UnityTest]
        public IEnumerator PrefabInstantiate_SyncAsyncCancel_AndActiveCloneSelfHealing() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckManagedInstantiateAndCloneSelfHealAsync("TestVFS/Hero");
        });

        [UnityTest]
        public IEnumerator RawFile_UnifiedHandle_FilePath_Stream_AndOptInMemoryCache() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckRawFilesAsync();
        });

        [UnityTest]
        public IEnumerator Scene_SyncAdditive_AsyncAllowSceneActivation_Cancel_AndAutoReleaseOnUnload() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckScenesAllowActivationAndAutoReleaseAsync();
        });

        [UnityTest]
        public IEnumerator ConcurrentAsyncLoad_SharedTask_AndSingleConsumerCancelIsolation() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckConcurrentAsyncLoadAndCancelIsolationAsync("TestVFS/Boss");
        });

        [UnityTest]
        public IEnumerator SyncTakeover_OfInFlightLocalAsyncLoad_SucceedsWithoutDuplicateBundleError() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            await VFSValidationCases.CheckSyncTakeoverOfInFlightAsyncLoadAsync("TestVFS/Hero");
        });

        [UnityTest]
        public IEnumerator AsyncDependencyChain_UnloadUnusedMidFlight_KeepsEarlierDependenciesPinned() => UniTask.ToCoroutine(async () =>
        {
            // P0-3 回归：Boss 依赖 Weapon（以及常驻 Shader）；当 Weapon 已加载完成、Boss 自身包仍在异步校验等待期间调用 UnloadUnusedAsync()，
            // 前序已加载的 Weapon 包必须被临时钉住而不被卸载，Boss 最终加载必须完整保留 Peer 引用。
            var gate = new UniTaskCompletionSource();
            var inner = new WindowsFileStorage();
            string bossPkgName = null;
            bool enteredBossVerify = false;

            var intercepted = new InterceptingStorage(inner, async (pkg, path, isPersistent, ct) =>
            {
                if (!string.IsNullOrEmpty(bossPkgName) &&
                    string.Equals(pkg.PackageName, bossPkgName, StringComparison.OrdinalIgnoreCase))
                {
                    enteredBossVerify = true;
                    await gate.Task.AttachExternalCancellation(ct);
                }
                return await inner.VerifyLocalPackageAsync(pkg, path, isPersistent, ct);
            });

            VirtualFileSystem.CustomStorageFactory = () => intercepted;
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            // 先解析 Boss 与其依赖 Weapon 的包名（先加载一次再彻底卸载，使缓存干净）
            string weaponPkgName;
            using (AssetHandle<GameObject> probeBoss = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Boss"))
            using (AssetHandle<GameObject> probeWeapon = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Weapon"))
            {
                Assert.IsTrue(probeBoss.IsSucceed, probeBoss.Error);
                Assert.IsTrue(probeWeapon.IsSucceed, probeWeapon.Error);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                bossPkgName = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Boss", StringComparison.OrdinalIgnoreCase)).PackageName;
                weaponPkgName = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Weapon", StringComparison.OrdinalIgnoreCase)).PackageName;
            }
            await VirtualFileSystem.UnloadUnusedAsync();
            Assert.IsFalse(string.IsNullOrEmpty(bossPkgName));
            Assert.IsFalse(string.IsNullOrEmpty(weaponPkgName));

            using (AsyncAssetHandle<GameObject> asyncBoss = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Boss"))
            {
                float deadline = Time.realtimeSinceStartup + 5f;
                while (!enteredBossVerify && Time.realtimeSinceStartup < deadline)
                    await UniTask.Yield();
                Assert.IsTrue(enteredBossVerify, "应已进入 Boss 自身包的异步校验等待阶段（此时 Weapon 依赖包已先加载完成）。");

                // 关键竞态注入：在 Boss 依赖链未全部加载完的空窗期调用 UnloadUnusedAsync()
                await VirtualFileSystem.UnloadUnusedAsync();

                VFSRuntimeSnapshot midSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                VFSPackageSnapshot weaponMid = midSnap.Packages.FirstOrDefault(
                    p => string.Equals(p.PackageName, weaponPkgName, StringComparison.OrdinalIgnoreCase));
                Assert.IsFalse(string.IsNullOrEmpty(weaponMid.PackageName), "UnloadUnusedAsync 不应卸载已加载完成并临时钉住的依赖包 Weapon。");
                Assert.GreaterOrEqual(weaponMid.RefCount, 1, "已加载完成的依赖包在整条依赖链完成前应保持 RefCount >= 1。");

                // 放行 Boss 加载完成
                gate.TrySetResult();
                await asyncBoss;
                Assert.IsTrue(asyncBoss.IsSucceed && asyncBoss.Asset != null, $"Boss 异步加载失败: {asyncBoss.Error}");

                VFSTestPeerLink link = asyncBoss.Asset.GetComponent<VFSTestPeerLink>();
                Assert.IsNotNull(link, "Boss 上的 VFSTestPeerLink 组件缺失。");
                Assert.IsNotNull(link.Peer, "Weapon 依赖包若在中途被 UnloadUnusedAsync 误卸载，Boss -> Weapon 引用会丢失！");
            }
        });

        [UnityTest]
        public IEnumerator ConcurrentSyncLoad_WithAsyncPreloadCancel_PreservesReadyPackageStatus() => UniTask.ToCoroutine(async () =>
        {
            // P1-7 回归：异步加载正停在 EnsurePackageLocalAsync 前置校验阶段 -> 主线程同步加载同一资产成功并加载 AB ->
            // 异步消费者取消触发 catch -> 绝不能把已就绪的 pkg.Status 覆写为 Canceled，后续加载绝不能二次调用 LoadFromFile 报错。
            var gate = new UniTaskCompletionSource();
            var inner = new WindowsFileStorage();
            string heroPkgName = null;
            bool enteredHeroVerify = false;

            var intercepted = new InterceptingStorage(inner, async (pkg, path, isPersistent, ct) =>
            {
                if (!string.IsNullOrEmpty(heroPkgName) &&
                    string.Equals(pkg.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase))
                {
                    enteredHeroVerify = true;
                    await gate.Task.AttachExternalCancellation(ct);
                }
                return await inner.VerifyLocalPackageAsync(pkg, path, isPersistent, ct);
            });

            VirtualFileSystem.CustomStorageFactory = () => intercepted;
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            using (AssetHandle<GameObject> probe = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
            {
                Assert.IsTrue(probe.IsSucceed, probe.Error);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                heroPkgName = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)).PackageName;
            }
            await VirtualFileSystem.UnloadUnusedAsync();

            using (AsyncAssetHandle<GameObject> asyncHero = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Hero"))
            {
                float deadline = Time.realtimeSinceStartup + 5f;
                while (!enteredHeroVerify && Time.realtimeSinceStartup < deadline)
                    await UniTask.Yield();
                Assert.IsTrue(enteredHeroVerify);

                // 主线程并发同步加载 Hero 成功（将 pkg.Bundle 加载到内存并置 Succeed）
                using (AssetHandle<GameObject> syncHero1 = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
                {
                    Assert.IsTrue(syncHero1.IsSucceed && syncHero1.Asset != null, syncHero1.Error);

                    // 取消异步消费者（触发 LoadPackageCoreAsync 的 OperationCanceledException 分支）
                    asyncHero.Cancel();
                    gate.TrySetCanceled();
                    await UniTask.Yield();
                    await UniTask.Yield();

                    // 验证包状态未被覆写为 Canceled，且第三次加载正常命中已加载的 AB（不报重复加载 AB 错误）
                    VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                    VFSPackageSnapshot heroPkgSnap = snap.Packages.First(p => string.Equals(p.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase));
                    Assert.AreEqual(VFSStatus.Succeed, heroPkgSnap.Status, "异步迟到取消绝不应覆写已被同步加载置为 Succeed 的包状态。");

                    using (AssetHandle<GameObject> syncHero2 = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
                    {
                        Assert.IsTrue(syncHero2.IsSucceed && ReferenceEquals(syncHero1.Asset, syncHero2.Asset),
                            $"后续加载应复用已加载资产而非失败: {syncHero2.Error}");
                    }
                }
            }
        });

        [UnityTest]
        public IEnumerator LoadSceneAsync_SingleModeSuspended_CancelUnblocksUnitySceneQueue() => UniTask.ToCoroutine(async () =>
        {
            // P1-6 回归：Single 场景 allowSceneActivation=false 挂起至 0.9 后调用 Cancel()，
            // 必须放行激活防止卡死 Unity 异步场景队列，后续异步场景加载仍可正常完成，且切走后 SceneBundle 正常回收无泄漏。
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            try
            {
                AsyncSceneHandle singleScene = VirtualFileSystem.LoadSceneAsync(
                    "TestVFS/VFS_LevelA",
                    mode: LoadSceneMode.Single,
                    allowSceneActivation: false);

                float deadline = Time.realtimeSinceStartup + 5f;
                while (singleScene.Progress < 0.9f && Time.realtimeSinceStartup < deadline)
                    await UniTask.Yield();

                LogAssert.Expect(LogType.Warning, new Regex(@"已进入 Unity Single 异步加载阶段"));
                singleScene.Cancel();
                await singleScene;
                Assert.AreEqual(VFSStatus.Canceled, singleScene.Status);

                // 等待 Single 场景完成放行激活，确认未在 0.9 永久停滞
                float activateDeadline = Time.realtimeSinceStartup + 5f;
                while (!SceneManager.GetSceneByName("VFS_LevelA").isLoaded && Time.realtimeSinceStartup < activateDeadline)
                    await UniTask.Yield();
                Assert.IsTrue(SceneManager.GetSceneByName("VFS_LevelA").isLoaded, "Single 场景取消后应放行激活，不能永久停滞在 0.9。");

                // 验证异步场景队列未卡死：紧接着异步加载 Additive 场景必须能正常完成并卸载
                AsyncSceneHandle nextScene = VirtualFileSystem.LoadSceneAsync(
                    "TestVFS/VFS_LevelB",
                    mode: LoadSceneMode.Additive,
                    allowSceneActivation: true);
                await nextScene;
                Assert.IsTrue(nextScene.IsSucceed && nextScene.Scene.IsValid(), $"后续场景加载失败或队列卡死: {nextScene.Error}");

                await SceneManager.UnloadSceneAsync(nextScene.Scene);

                // 切到临时空场景并卸载 VFS_LevelA，同时验证放行后的 Single 场景包计数可被 sceneUnloaded 正常回收且不污染后续场景测试
                Scene cleanupScene = SceneManager.CreateScene("VFS_SingleCancelCleanup_" + Guid.NewGuid().ToString("N"));
                SceneManager.SetActiveScene(cleanupScene);
                Scene levelA = SceneManager.GetSceneByName("VFS_LevelA");
                if (levelA.IsValid() && levelA.isLoaded)
                    await SceneManager.UnloadSceneAsync(levelA);

                await VirtualFileSystem.UnloadUnusedAsync();
                Assert.IsFalse(SceneManager.GetSceneByName("VFS_LevelA").isLoaded, "测试结束后 VFS_LevelA 应已卸载干净。");
                VFSRuntimeSnapshot afterUnload = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                Assert.IsFalse(
                    afterUnload.Packages.Any(p => p.PackageType == VFSPackageType.SceneBundle),
                    "卸载放行后的 Single 场景后，其 SceneBundle 应自动归零并被回收，不应泄漏。");
            }
            finally
            {
                Scene leftoverA = SceneManager.GetSceneByName("VFS_LevelA");
                if (leftoverA.IsValid() && leftoverA.isLoaded)
                {
                    if (SceneManager.sceneCount <= 1)
                    {
                        Scene fallbackScene = SceneManager.CreateScene("VFS_SingleCancelFallback_" + Guid.NewGuid().ToString("N"));
                        SceneManager.SetActiveScene(fallbackScene);
                    }
                    await SceneManager.UnloadSceneAsync(leftoverA);
                }
            }
        });

        private sealed class InterceptingStorage : IFileStorage
        {
            private readonly IFileStorage inner;
            private readonly Func<VFSPackageInfo, string, bool, CancellationToken, UniTask<bool>> verifyAsyncOverride;

            public InterceptingStorage(
                IFileStorage inner,
                Func<VFSPackageInfo, string, bool, CancellationToken, UniTask<bool>> verifyAsyncOverride)
            {
                this.inner = inner;
                this.verifyAsyncOverride = verifyAsyncOverride;
            }

            public bool TryReadPersistentManifest(out byte[] bytes, out string hash) => inner.TryReadPersistentManifest(out bytes, out hash);
            public bool TryReadPersistentManifest(string resVersion, out byte[] bytes, out string hash) => inner.TryReadPersistentManifest(resVersion, out bytes, out hash);
            public UniTask<VFSManifestReadResult> ReadBuildInManifestAsync(CancellationToken ct = default) => inner.ReadBuildInManifestAsync(ct);
            public void WritePersistentManifest(string resVersion, byte[] bytes, string hash) => inner.WritePersistentManifest(resVersion, bytes, hash);
            public void WritePersistentManifest(string resVersion, byte[] bytes, string hash, bool updateVersionPointer) => inner.WritePersistentManifest(resVersion, bytes, hash, updateVersionPointer);
            public void DeletePersistentManifest() => inner.DeletePersistentManifest();
            public bool TryResolveLocalPackage(VFSPackageInfo package, out string filePath, out bool isPersistent) => inner.TryResolveLocalPackage(package, out filePath, out isPersistent);
            public bool IsLocalPackageVerifiedFast(VFSPackageInfo package, out string filePath, out bool isPersistent) => inner.IsLocalPackageVerifiedFast(package, out filePath, out isPersistent);
            public void InvalidateVerifiedPackage(VFSPackageInfo package, bool deleteCorruptedPersistentFile = false) => inner.InvalidateVerifiedPackage(package, deleteCorruptedPersistentFile);
            public void FlushVerifiedCache() => inner.FlushVerifiedCache();
            public bool AreAllPackagesLocallyPresent(VFSManifest manifest, out string missingDetail) => inner.AreAllPackagesLocallyPresent(manifest, out missingDetail);
            public bool VerifyLocalPackageSync(VFSPackageInfo package, string filePath, bool isPersistent) => inner.VerifyLocalPackageSync(package, filePath, isPersistent);
            public UniTask<bool> VerifyLocalPackageAsync(VFSPackageInfo package, string filePath, bool isPersistent, CancellationToken ct = default) =>
                verifyAsyncOverride != null ? verifyAsyncOverride(package, filePath, isPersistent, ct) : inner.VerifyLocalPackageAsync(package, filePath, isPersistent, ct);
            public UniTask<string> CommitDownloadedPackageAsync(VFSPackageInfo package, string tempFilePath, CancellationToken ct = default) => inner.CommitDownloadedPackageAsync(package, tempFilePath, ct);
            public string GetTempDownloadPath(VFSPackageInfo package) => inner.GetTempDownloadPath(package);
            public void CleanUnusedPersistentFiles(VFSManifest activeManifest, HashSet<string> protectedPackageFileNames = null) => inner.CleanUnusedPersistentFiles(activeManifest, protectedPackageFileNames);
            public ulong GetPersistentCacheSizeBytes() => inner.GetPersistentCacheSizeBytes();
            public UniTask<VFSDiskCoverageSnapshot> ComputeDiskCoverageAsync(VFSManifest manifest, IReadOnlyCollection<string> loadedPackageNames = null, CancellationToken ct = default) =>
                inner.ComputeDiskCoverageAsync(manifest, loadedPackageNames, ct);
            public void ClearAllPersistentCache(HashSet<string> protectedPackageFileNames = null) => inner.ClearAllPersistentCache(protectedPackageFileNames);
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator EditorAssetDatabaseBackend_ParitySmokeTest() => UniTask.ToCoroutine(async () =>
        {
            Assert.IsNotNull(VirtualFileSystem.EditorSimulationBackendFactory, "Editor 模拟后端工厂未注册。");
            VirtualFileSystem.EditorBackendFactory = VirtualFileSystem.EditorSimulationBackendFactory;

            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
            Assert.AreEqual("EditorAssetDatabase", VirtualFileSystem.CaptureDiagnosticsSnapshot().BackendName);

            VFSValidationCases.CheckQueriesAndPrefix();
            await VFSValidationCases.CheckSubAssetsSingleAndAllAsync();
            await VFSValidationCases.CheckRawFilesAsync();

            GameObject go = VirtualFileSystem.Instantiate("TestVFS/Hero");
            Assert.IsNotNull(go);
            GameObject clone = UnityEngine.Object.Instantiate(go);
            Assert.AreEqual(2, VFSValidationCases.GetAssetRefCount("TestVFS/Hero"));
            VirtualFileSystem.ReleaseInstance(go);
            UnityEngine.Object.Destroy(clone);
            await UniTask.Yield();
            await VirtualFileSystem.UnloadUnusedAsync();
            Assert.AreEqual(0, VFSValidationCases.GetAssetRefCount("TestVFS/Hero"));
        });
#endif

        [UnityTest]
        public IEnumerator IdleUnloadDelaySeconds_BuiltInAutoDriverUnloadsZeroRefPackageWithoutManualTick() => UniTask.ToCoroutine(async () =>
        {
            // P2-10 回归：仅配置 VFSInitOptions.IdleUnloadDelaySeconds > 0，不手动调用 TickIdleUnload / UnloadUnusedAsync，
            // 释放句柄后框架内置自动驱动应按期卸载零引用包，同时常驻包不受影响；将延迟设为 0 后自动停止回收。
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Standalone,
                IdleUnloadDelaySeconds = 0.2f
            });

            string heroPkgName;
            using (AssetHandle<GameObject> handle = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
            {
                Assert.IsTrue(handle.IsSucceed, handle.Error);
                VFSRuntimeSnapshot loadedSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                heroPkgName = loadedSnap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)).PackageName;
                Assert.IsTrue(loadedSnap.Packages.Any(p => string.Equals(p.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase)));
            }

            // 不调用 TickIdleUnload / UnloadUnusedAsync，等待内置自动驱动回收零引用 Hero 包
            float deadline = Time.realtimeSinceStartup + 3f;
            bool unloaded = false;
            while (Time.realtimeSinceStartup < deadline)
            {
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                if (!snap.Packages.Any(p => string.Equals(p.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase)))
                {
                    unloaded = true;
                    break;
                }
                await UniTask.Yield();
            }

            Assert.IsTrue(unloaded, "设置 IdleUnloadDelaySeconds > 0 后，内置自动驱动应在无需手动调用 TickIdleUnload 的情况下卸载零引用包。");
            Assert.IsTrue(
                VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(
                    p => string.Equals(p.PackageName, VFSManifest.CustomShadersPackageName, StringComparison.OrdinalIgnoreCase)),
                "内置空闲自动卸载绝不应卸载常驻包。");

            // 动态关闭自动驱动（SetIdleUnloadDelay(0)），再次加载并释放后不应自动卸载
            VirtualFileSystem.SetIdleUnloadDelay(0f);
            using (AssetHandle<GameObject> handle2 = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
            {
                Assert.IsTrue(handle2.IsSucceed, handle2.Error);
            }

            await UniTask.Delay(TimeSpan.FromSeconds(0.5), ignoreTimeScale: true);
            Assert.IsTrue(
                VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(
                    p => string.Equals(p.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase)),
                "SetIdleUnloadDelay(0) 关闭自动驱动后，零引用包应保持滞留直至显式 UnloadUnusedAsync。");
        });

        [UnityTest]
        public IEnumerator ConcurrentAsyncConsumers_ShareProgress_EvenWhenFirstConsumerCancels() => UniTask.ToCoroutine(async () =>
        {
            // P2-8 回归：多消费者并发加载同一资产时应共享实时进度；
            // 即便首个消费者中途 Cancel（且未调用 Release），后续消费者仍应看到真实中间进度并顺利完成，且无引用泄漏。
            var gate = new UniTaskCompletionSource();
            var inner = new WindowsFileStorage();
            string bossPkgName = null;
            bool enteredBossVerify = false;

            var intercepted = new InterceptingStorage(inner, async (pkg, path, isPersistent, ct) =>
            {
                if (!string.IsNullOrEmpty(bossPkgName) &&
                    string.Equals(pkg.PackageName, bossPkgName, StringComparison.OrdinalIgnoreCase))
                {
                    enteredBossVerify = true;
                    await gate.Task.AttachExternalCancellation(ct);
                }
                return await inner.VerifyLocalPackageAsync(pkg, path, isPersistent, ct);
            });

            VirtualFileSystem.CustomStorageFactory = () => intercepted;
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            using (AssetHandle<GameObject> probeBoss = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Boss"))
            {
                Assert.IsTrue(probeBoss.IsSucceed, probeBoss.Error);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                bossPkgName = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Boss", StringComparison.OrdinalIgnoreCase)).PackageName;
            }
            await VirtualFileSystem.UnloadUnusedAsync();

            AsyncAssetHandle<GameObject> consumer1 = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Boss");
            float deadline = Time.realtimeSinceStartup + 5f;
            while (!enteredBossVerify && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield();
            Assert.IsTrue(enteredBossVerify, "应已进入 Boss 包校验暂停点（此时前置依赖已加载完成）。");

            using (AsyncAssetHandle<GameObject> consumer2 = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Boss"))
            {
                Assert.Greater(consumer1.Progress, 0f, "首个消费者在完成前置依赖后进度应大于 0。");
                Assert.Less(consumer1.Progress, 1f, "主包尚未加载完成时进度应小于 1。");
                Assert.AreEqual(consumer1.Progress, consumer2.Progress, 0.001f, "并发加入的第二个消费者应共享实时加载进度而非停在 0。");

                // 首个消费者仅 Cancel 且不调用 Release，不应影响第二个消费者的进度与完成
                consumer1.Cancel();
                await consumer1;
                Assert.AreEqual(VFSStatus.Canceled, consumer1.Status);
                Assert.AreEqual(VFSStatus.Loading, consumer2.Status);
                Assert.Greater(consumer2.Progress, 0f, "首个消费者取消后，第二个消费者进度仍应保持有效中间值。");

                gate.TrySetResult();
                await consumer2;
                Assert.IsTrue(consumer2.IsSucceed && consumer2.Asset != null, $"第二个消费者应正常完成: {consumer2.Error}");
                Assert.AreEqual(1f, consumer2.Progress, 0.001f);
            }

            await VirtualFileSystem.UnloadUnusedAsync();
            Assert.AreEqual(0, VFSValidationCases.GetAssetRefCount("TestVFS/Boss"), "所有消费者结束/取消后资产引用计数应归零。");
            Assert.IsFalse(
                VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(
                    p => string.Equals(p.PackageName, bossPkgName, StringComparison.OrdinalIgnoreCase)),
                "Boss 包应正常卸载，不应因 consumer1 未调用 Release 而泄漏。");

            // 事后补调已取消句柄的 Release 必须幂等且不抛 ObjectDisposedException
            Assert.DoesNotThrow(() => consumer1.Release());
        });

        [UnityTest]
        public IEnumerator AsyncLoad_CancelWithoutRelease_DoesNotLeakRefOrThrowOnLateRelease() => UniTask.ToCoroutine(async () =>
        {
            // P2-8 回归：单消费者仅调用 Cancel() 而不调用 Release()，
            // 应自动释放 consumerCts 与资产引用计数、干净卸载包体，事后补调 Release() 不抛 ObjectDisposedException，且再次加载可正常成功。
            var gate = new UniTaskCompletionSource();
            var inner = new WindowsFileStorage();
            string heroPkgName = null;
            bool enteredHeroVerify = false;

            var intercepted = new InterceptingStorage(inner, async (pkg, path, isPersistent, ct) =>
            {
                if (!string.IsNullOrEmpty(heroPkgName) &&
                    string.Equals(pkg.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase))
                {
                    enteredHeroVerify = true;
                    await gate.Task.AttachExternalCancellation(ct);
                }
                return await inner.VerifyLocalPackageAsync(pkg, path, isPersistent, ct);
            });

            VirtualFileSystem.CustomStorageFactory = () => intercepted;
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            using (AssetHandle<GameObject> probe = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
            {
                Assert.IsTrue(probe.IsSucceed, probe.Error);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                heroPkgName = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)).PackageName;
            }
            await VirtualFileSystem.UnloadUnusedAsync();

            AsyncAssetHandle<GameObject> canceledHandle = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Hero");
            float deadline = Time.realtimeSinceStartup + 5f;
            while (!enteredHeroVerify && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield();
            Assert.IsTrue(enteredHeroVerify);

            // 仅调用 Cancel，不调用 Release
            canceledHandle.Cancel();
            await canceledHandle;
            await UniTask.Yield();
            await UniTask.Yield();
            Assert.AreEqual(VFSStatus.Canceled, canceledHandle.Status);

            await VirtualFileSystem.UnloadUnusedAsync();
            Assert.AreEqual(0, VFSValidationCases.GetAssetRefCount("TestVFS/Hero"), "仅调用 Cancel 后资产引用计数应已归零。");
            Assert.IsFalse(
                VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(
                    p => string.Equals(p.PackageName, heroPkgName, StringComparison.OrdinalIgnoreCase)),
                "仅调用 Cancel 后零引用包应可被正常卸载。");

            // 事后再次调用 Release 必须安全幂等（不能对已 Dispose 的 CTS 抛 ObjectDisposedException）
            Assert.DoesNotThrow(() => canceledHandle.Release());

            // 再次正常加载同一资产应恢复成功
            gate.TrySetResult();
            using (AsyncAssetHandle<GameObject> retryHandle = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Hero"))
            {
                await retryHandle;
                Assert.IsTrue(retryHandle.IsSucceed && retryHandle.Asset != null, $"取消后重试加载应成功: {retryHandle.Error}");
            }
        });

        [UnityTest]
        public IEnumerator Shutdown_DuringSuspendedSceneLoad_UnblocksQueueAndAllowsCleanReinit() => UniTask.ToCoroutine(async () =>
        {
            // v1.1.1 回归：Additive 场景在 allowSceneActivation=false 挂起至 0.9 期间调用 VirtualFileSystem.Shutdown()，
            // 必须放行挂起操作避免阻塞 Unity 异步场景队列，不抛异常，且重新 InitAsync 后可正常加载与卸载场景无泄漏。
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            try
            {
                AsyncSceneHandle suspended = VirtualFileSystem.LoadSceneAsync(
                    "TestVFS/VFS_LevelB",
                    mode: LoadSceneMode.Additive,
                    allowSceneActivation: false);

                float deadline = Time.realtimeSinceStartup + 5f;
                while (suspended.Progress < 0.9f && Time.realtimeSinceStartup < deadline)
                    await UniTask.Yield();
                Assert.GreaterOrEqual(suspended.Progress, 0.9f, "Additive 场景应已挂起至原生加载 0.9 阶段。");

                // 挂起期间直接 Shutdown：在途 AsyncSceneHandle 必须立即转为 Canceled/IsDone，await 不得永久挂起
                Assert.DoesNotThrow(() => VirtualFileSystem.Shutdown());
                Assert.IsTrue(suspended.IsDone, "Shutdown 后在途 AsyncSceneHandle.IsDone 必须为 true，不能永久停在 Loading。");
                Assert.AreEqual(VFSStatus.Canceled, suspended.Status, "Shutdown 后在途 AsyncSceneHandle 状态应为 Canceled。");
                await suspended;

                // 等待被放行的原生场景操作完成，确认 Unity 场景队列未卡死
                float settleDeadline = Time.realtimeSinceStartup + 5f;
                while (!SceneManager.GetSceneByName("VFS_LevelB").isLoaded && Time.realtimeSinceStartup < settleDeadline)
                    await UniTask.Yield();

                Scene leftover = SceneManager.GetSceneByName("VFS_LevelB");
                if (leftover.IsValid() && leftover.isLoaded)
                    await SceneManager.UnloadSceneAsync(leftover);

                // 重新初始化 VFS 并再次完整加载/卸载同一场景，验证引擎队列与包仓库均恢复干净
                await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });
                AsyncSceneHandle reload = VirtualFileSystem.LoadSceneAsync(
                    "TestVFS/VFS_LevelB",
                    mode: LoadSceneMode.Additive,
                    allowSceneActivation: true);
                await reload;
                Assert.IsTrue(reload.IsSucceed && reload.Scene.IsValid(), $"Shutdown 重启后场景加载应正常成功: {reload.Error}");

                await SceneManager.UnloadSceneAsync(reload.Scene);
                await VirtualFileSystem.UnloadUnusedAsync();
                Assert.IsFalse(
                    VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(p => p.PackageType == VFSPackageType.SceneBundle),
                    "重启并卸载场景后不应残留 SceneBundle 泄漏。");
            }
            finally
            {
                Scene leftoverB = SceneManager.GetSceneByName("VFS_LevelB");
                if (leftoverB.IsValid() && leftoverB.isLoaded && SceneManager.sceneCount > 1)
                    await SceneManager.UnloadSceneAsync(leftoverB);
            }
        });

        [UnityTest]
        public IEnumerator Shutdown_DuringSceneDependencyLoading_MarksHandleCanceledWithoutHanging() => UniTask.ToCoroutine(async () =>
        {
            // v1.1.2 回归：场景加载尚在依赖包异步校验阶段时调用 Shutdown()，
            // 在途 AsyncSceneHandle 必须立即完成为 Canceled，await 绝不永久挂起。
            var gate = new UniTaskCompletionSource();
            var inner = new WindowsFileStorage();
            bool enteredScenePkgVerify = false;

            var intercepted = new InterceptingStorage(inner, async (pkg, path, isPersistent, ct) =>
            {
                if (pkg.PackageType == VFSPackageType.SceneBundle)
                {
                    enteredScenePkgVerify = true;
                    await gate.Task.AttachExternalCancellation(ct);
                }
                return await inner.VerifyLocalPackageAsync(pkg, path, isPersistent, ct);
            });

            VirtualFileSystem.CustomStorageFactory = () => intercepted;
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            AsyncSceneHandle sceneHandle = VirtualFileSystem.LoadSceneAsync("TestVFS/VFS_LevelB", LoadSceneMode.Additive);
            float deadline = Time.realtimeSinceStartup + 5f;
            while (!enteredScenePkgVerify && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield();
            Assert.IsTrue(enteredScenePkgVerify, "应已停留在 SceneBundle 依赖包异步校验阶段。");

            VirtualFileSystem.Shutdown();
            Assert.IsTrue(sceneHandle.IsDone, "依赖加载阶段 Shutdown 后 AsyncSceneHandle 必须立刻 IsDone。");
            Assert.AreEqual(VFSStatus.Canceled, sceneHandle.Status);
            await sceneHandle;
        });

        [UnityTest]
        public IEnumerator RuntimeBundle_LoadComponent_AndStrongTypedInstantiate_SucceedsWithoutLeaks() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            string cyclePkgName;
            using (AssetHandle<VFSTestPeerLink> syncComp = VirtualFileSystem.LoadAsset<VFSTestPeerLink>("TestVFS/CycleA"))
            {
                Assert.IsTrue(syncComp.IsSucceed && syncComp.Asset != null, $"真实 AB 后端同步加载 Component 失败: {syncComp.Error}");
                Assert.IsNotNull(syncComp.Asset.Peer, "CycleA 的 VFSTestPeerLink.Peer 应有效。");
                cyclePkgName = VirtualFileSystem.CaptureDiagnosticsSnapshot().Assets
                    .First(a => string.Equals(a.VfsPath, "TestVFS/CycleA", StringComparison.OrdinalIgnoreCase)).PackageName;
            }

            using (AsyncAssetHandle<VFSTestPeerLink> asyncComp = VirtualFileSystem.LoadAssetAsync<VFSTestPeerLink>("TestVFS/CycleA"))
            {
                await asyncComp;
                Assert.IsTrue(asyncComp.IsSucceed && asyncComp.Asset != null, $"真实 AB 后端异步加载 Component 失败: {asyncComp.Error}");
            }

            // 强类型同步与异步组件实例化 + ReleaseInstance(Component) 自动归还计数
            VFSTestPeerLink syncInst = VirtualFileSystem.Instantiate<VFSTestPeerLink>("TestVFS/CycleA");
            Assert.IsNotNull(syncInst);
            VirtualFileSystem.ReleaseInstance(syncInst);

            AsyncInstantiateHandle<VFSTestPeerLink> asyncInst = VirtualFileSystem.InstantiateAsync<VFSTestPeerLink>("TestVFS/CycleA");
            await asyncInst;
            Assert.IsTrue(asyncInst.IsSucceed && asyncInst.Instance != null && asyncInst.GameObject != null,
                $"强类型异步组件实例化失败: {asyncInst.Error}");
            VirtualFileSystem.ReleaseInstance(asyncInst.Instance);

            // 目标组件不存在于预制体时，不得产出残留物体也不得泄漏引用计数
            Assert.IsNull(VirtualFileSystem.Instantiate<AudioSource>("TestVFS/Hero"));
            AsyncInstantiateHandle<AudioSource> missingCompInst = VirtualFileSystem.InstantiateAsync<AudioSource>("TestVFS/Hero");
            await missingCompInst;
            Assert.AreEqual(VFSStatus.Failed, missingCompInst.Status);
            Assert.IsNull(missingCompInst.Instance);
            Assert.IsNull(missingCompInst.GameObject);

            await UniTask.Yield();
            await VirtualFileSystem.UnloadUnusedAsync();

            VFSRuntimeSnapshot afterUnload = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsFalse(
                afterUnload.Packages.Any(p => string.Equals(p.PackageName, cyclePkgName, StringComparison.OrdinalIgnoreCase)),
                "强类型组件加载与实例化全部释放后，CycleA 所在包应被 UnloadUnusedAsync 回收。");
        });

        [UnityTest]
        public IEnumerator AsyncLoadFailure_WithoutManualRelease_DoesNotLeakRefCountOrPackages() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            // 刻意用错误类型异步加载 Hero（AB 加载成功后，资产按 AudioClip 类型加载失败），且故意不调用 Release()
            AsyncAssetHandle<AudioClip> failed = VirtualFileSystem.LoadAssetAsync<AudioClip>("TestVFS/Hero");
            await failed;
            Assert.AreEqual(VFSStatus.Failed, failed.Status);
            Assert.IsNull(failed.Asset);

            await VirtualFileSystem.UnloadUnusedAsync();
            VFSRuntimeSnapshot afterFailUnload = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            Assert.IsFalse(
                afterFailUnload.Assets.Any(a => string.Equals(a.VfsPath, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)),
                "异步加载失败后即使业务未手动 Release，也不应残留 RefCount > 0 的失败资产条目。");
            Assert.IsFalse(
                afterFailUnload.Packages.Any(p => !p.IsResident),
                "异步加载失败后依赖包必须立即归还计数，UnloadUnusedAsync 后不应残留非常驻包。");

            // 后续按正确类型再次加载并释放，应完全正常且无泄漏
            using (AsyncAssetHandle<GameObject> retry = VirtualFileSystem.LoadAssetAsync<GameObject>("TestVFS/Hero"))
            {
                await retry;
                Assert.IsTrue(retry.IsSucceed && retry.Asset != null, retry.Error);
            }
            await VirtualFileSystem.UnloadUnusedAsync();
            Assert.IsFalse(VirtualFileSystem.CaptureDiagnosticsSnapshot().Packages.Any(p => !p.IsResident));
        });

        [UnityTest]
        public IEnumerator SubAssetsHandle_Assets_ReturnsZeroAllocTypedArray() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            using (SubAssetsHandle<Sprite> syncHandle = VirtualFileSystem.LoadAllSubAssets<Sprite>("TestVFS/Test_SpriteSheet"))
            {
                Assert.IsTrue(syncHandle.IsSucceed, syncHandle.Error);
                IReadOnlyList<Sprite> first = syncHandle.Assets;
                IReadOnlyList<Sprite> second = syncHandle.Assets;
                Assert.IsInstanceOf<Sprite[]>(first, "底层应直接保存真实类型 T[]，避免每次访问重新分配数组。");
                Assert.AreSame(first, second, "连续访问 SubAssetsHandle<T>.Assets 应返回同一数组实例（零重复分配）。");
                Assert.GreaterOrEqual(first.Count, 4);
            }

            using (AsyncSubAssetsHandle<Sprite> asyncHandle = VirtualFileSystem.LoadAllSubAssetsAsync<Sprite>("TestVFS/Test_SpriteSheet"))
            {
                await asyncHandle;
                Assert.IsTrue(asyncHandle.IsSucceed, asyncHandle.Error);
                IReadOnlyList<Sprite> first = asyncHandle.Assets;
                IReadOnlyList<Sprite> second = asyncHandle.Assets;
                Assert.IsInstanceOf<Sprite[]>(first, "异步子资产句柄底层也应直接保存真实类型 T[]。");
                Assert.AreSame(first, second, "连续访问 AsyncSubAssetsHandle<T>.Assets 应返回同一数组实例（零重复分配）。");
                Assert.GreaterOrEqual(first.Count, 4);
            }
        });

        [UnityTest]
        public IEnumerator VFSAssetReference_OverloadsAndFluentExtensions_WorkOnRealBundleBackend() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            string cycleAGuid;
            string heroGuid;
            string sheetGuid;
            string rawGuid;
            using (AssetHandle<GameObject> h1 = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/CycleA"))
            using (AssetHandle<GameObject> h2 = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/Hero"))
            using (AssetHandle<Texture2D> h3 = VirtualFileSystem.LoadAsset<Texture2D>("TestVFS/Test_SpriteSheet"))
            using (RawAssetHandle h4 = VirtualFileSystem.LoadRawFile("TestVFS/TestConfig"))
            {
                Assert.IsTrue(h1.IsSucceed && h2.IsSucceed && h3.IsSucceed && h4.IsSucceed);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                cycleAGuid = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/CycleA", StringComparison.OrdinalIgnoreCase)).Guid;
                heroGuid = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)).Guid;
                sheetGuid = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/Test_SpriteSheet", StringComparison.OrdinalIgnoreCase)).Guid;
                rawGuid = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/TestConfig", StringComparison.OrdinalIgnoreCase)).Guid;
            }
            await VirtualFileSystem.UnloadUnusedAsync();

            var peerRef = new VFSAssetReference<VFSTestPeerLink>(cycleAGuid);
            var heroRef = new VFSAssetReference<GameObject>(heroGuid);
            var sheetTexRef = new VFSAssetReference<Texture2D>(sheetGuid);
            var sheetSpriteRef = new VFSAssetReference<Sprite>(sheetGuid);
            var rawRef = new VFSRawReference(rawGuid);

            Assert.IsTrue(peerRef.Contains() && peerRef.IsLocallyReady());
            Assert.IsTrue(heroRef.Contains() && heroRef.IsLocallyReady());
            Assert.IsTrue(rawRef.Contains() && rawRef.IsLocallyReady());

            // 扩展方法加载 Component、GameObject 与实例化
            using (AssetHandle<VFSTestPeerLink> h = peerRef.LoadAsset())
                Assert.IsTrue(h.IsSucceed && h.Asset != null, h.Error);
            using (AsyncAssetHandle<VFSTestPeerLink> ah = peerRef.LoadAssetAsync())
            {
                await ah;
                Assert.IsTrue(ah.IsSucceed && ah.Asset != null, ah.Error);
            }

            VFSTestPeerLink instComp = peerRef.Instantiate();
            Assert.IsNotNull(instComp);
            VirtualFileSystem.ReleaseInstance(instComp);

            AsyncInstantiateHandle<VFSTestPeerLink> asyncInstComp = peerRef.InstantiateAsync();
            await asyncInstComp;
            Assert.IsTrue(asyncInstComp.IsSucceed && asyncInstComp.Instance != null, asyncInstComp.Error);
            VirtualFileSystem.ReleaseInstance(asyncInstComp.Instance);

            GameObject heroGo = heroRef.Instantiate();
            Assert.IsNotNull(heroGo);
            VirtualFileSystem.ReleaseInstance(heroGo);

            // LoadAllSubAssets 弱引用重载与扩展方法
            using (SubAssetsHandle<Sprite> subByTexRef = VirtualFileSystem.LoadAllSubAssets<Sprite>(sheetTexRef))
                Assert.IsTrue(subByTexRef.IsSucceed && subByTexRef.Assets.Count >= 4, subByTexRef.Error);
            using (AsyncSubAssetsHandle<Sprite> subBySpriteRef = sheetSpriteRef.LoadAllSubAssetsAsync())
            {
                await subBySpriteRef;
                Assert.IsTrue(subBySpriteRef.IsSucceed && subBySpriteRef.Assets.Count >= 4, subBySpriteRef.Error);
            }

            // VFSRawReference 扩展方法
            using (RawAssetHandle rSync = rawRef.LoadRawFile())
                Assert.IsTrue(rSync.IsSucceed && !string.IsNullOrEmpty(rSync.FilePath), rSync.Error);
            using (AsyncRawAssetHandle rAsync = rawRef.LoadRawFileAsync())
            {
                await rAsync;
                Assert.IsTrue(rAsync.IsSucceed && !string.IsNullOrEmpty(rAsync.FilePath), rAsync.Error);
            }

            // CreateDownload 弱引用重载与扩展方法（Standalone 下本地均已就绪，PendingPackageCount == 0）
            VFSDownloadHandle dlSingle = peerRef.CreateDownload();
            Assert.AreEqual(0, dlSingle.PendingPackageCount);
            VFSDownloadHandle dlBatch = VirtualFileSystem.CreateDownload(new VFSAssetReference[] { peerRef, heroRef, rawRef });
            Assert.AreEqual(0, dlBatch.PendingPackageCount);

            // null 引用安全校验（不抛 NullReferenceException）
            VFSAssetReference<Sprite> nullSpriteRef = null;
            VFSAssetReference<GameObject> nullPrefabRef = null;
            Assert.IsFalse(nullSpriteRef.Contains());
            Assert.IsFalse(nullSpriteRef.IsLocallyReady());
            Assert.IsNull(nullPrefabRef.Instantiate());
            using (AssetHandle<Sprite> nullLoad = nullSpriteRef.LoadAsset())
                Assert.AreEqual(VFSStatus.Failed, nullLoad.Status);
        });

        [UnityTest]
        public IEnumerator TypeOverloads_PrefixReadiness_AndSceneParametersRef_WorkOnRealBundleBackend() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(new VFSInitOptions { PlayMode = VFSPlayMode.Standalone });

            // 1. 目录前缀本地就绪查询
            Assert.IsTrue(VirtualFileSystem.IsLocallyReadyByPrefix("TestVFS"));
            Assert.IsTrue(VirtualFileSystem.IsLocallyReadyByPrefix("TestVFS/03_MergeIcons"));
            Assert.IsFalse(VirtualFileSystem.IsLocallyReadyByPrefix("TestVFS/NotExistFolder"), "不存在的目录前缀不应误判为就绪。");

            // 获取 CycleA 的 GUID
            string cycleAGuid;
            using (AssetHandle<GameObject> tmp = VirtualFileSystem.LoadAsset<GameObject>("TestVFS/CycleA"))
            {
                Assert.IsTrue(tmp.IsSucceed);
                VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                cycleAGuid = snap.Assets.First(a => string.Equals(a.VfsPath, "TestVFS/CycleA", StringComparison.OrdinalIgnoreCase)).Guid;
            }
            await VirtualFileSystem.UnloadUnusedAsync();

            // 1b. 运行时 Type 非泛型资产加载（路径 + 弱引用，同步 + 异步）
            using (AssetHandle byTypeSync = VirtualFileSystem.LoadAsset("TestVFS/CycleA", typeof(VFSTestPeerLink)))
            {
                Assert.IsTrue(byTypeSync.IsSucceed, byTypeSync.Error);
                Assert.IsInstanceOf<VFSTestPeerLink>(byTypeSync.Asset);
            }

            using (AsyncAssetHandle byTypeAsync = VirtualFileSystem.LoadAssetAsync("TestVFS/CycleA", typeof(VFSTestPeerLink)))
            {
                await byTypeAsync;
                Assert.IsTrue(byTypeAsync.IsSucceed, byTypeAsync.Error);
                Assert.IsInstanceOf<VFSTestPeerLink>(byTypeAsync.Asset);
            }

            var baseRef = new VFSAssetReference(cycleAGuid);
            using (AssetHandle refTypeSync = VirtualFileSystem.LoadAsset(baseRef, typeof(VFSTestPeerLink)))
            {
                Assert.IsTrue(refTypeSync.IsSucceed, refTypeSync.Error);
                Assert.IsInstanceOf<VFSTestPeerLink>(refTypeSync.Asset);
            }
            using (AsyncAssetHandle refTypeAsync = VirtualFileSystem.LoadAssetAsync(baseRef, typeof(VFSTestPeerLink)))
            {
                await refTypeAsync;
                Assert.IsTrue(refTypeAsync.IsSucceed, refTypeAsync.Error);
                Assert.IsInstanceOf<VFSTestPeerLink>(refTypeAsync.Asset);
            }

            // 2. 运行时 Type 子资产加载（同步 + 异步）
            using (AssetHandle subSync = VirtualFileSystem.LoadSubAsset("TestVFS/Test_SpriteSheet", "Slice_Blue", typeof(Sprite)))
            {
                Assert.IsTrue(subSync.IsSucceed, subSync.Error);
                Assert.IsInstanceOf<Sprite>(subSync.Asset);
                Assert.AreEqual("Slice_Blue", subSync.Asset.name);
            }
            using (AsyncAssetHandle subAsync = VirtualFileSystem.LoadSubAssetAsync("TestVFS/Test_SpriteSheet", "Slice_Green", typeof(Sprite)))
            {
                await subAsync;
                Assert.IsTrue(subAsync.IsSucceed, subAsync.Error);
                Assert.IsInstanceOf<Sprite>(subAsync.Asset);
                Assert.AreEqual("Slice_Green", subAsync.Asset.name);
            }

            // 非 UnityEngine.Object 类型应静默返回 Failed 句柄而非抛异常
            using (AssetHandle badType = VirtualFileSystem.LoadAsset("TestVFS/CycleA", typeof(string)))
                Assert.AreEqual(VFSStatus.Failed, badType.Status);

            // 3. VFSSceneReference 的 LoadSceneParameters 重载（静态方法 + 扩展方法）
            VFSManifest manifest = VFSManifest.FromBinary(File.ReadAllBytes(VFSPaths.GetBuildInManifestBinaryPath(VirtualFileSystem.CurrentManifestVersion)));
            Assert.IsTrue(manifest.TryGetAssetByPath("TestVFS/VFS_LevelA", out VFSAssetInfo levelInfo));
            var sceneRef = new VFSSceneReference(levelInfo.Guid);

            SceneHandle sh1 = sceneRef.LoadScene(new LoadSceneParameters(LoadSceneMode.Additive, LocalPhysicsMode.None));
            Assert.IsTrue(sh1.IsSucceed && sh1.Scene.IsValid(), sh1.Error);
            await UniTask.WaitUntil(() => sh1.Scene.isLoaded);
            await SceneManager.UnloadSceneAsync(sh1.Scene);

            SceneHandle sh2 = VirtualFileSystem.LoadScene(sceneRef, new LoadSceneParameters(LoadSceneMode.Additive));
            Assert.IsTrue(sh2.IsSucceed && sh2.Scene.IsValid(), sh2.Error);
            await UniTask.WaitUntil(() => sh2.Scene.isLoaded);
            await SceneManager.UnloadSceneAsync(sh2.Scene);
        });
    }
}
