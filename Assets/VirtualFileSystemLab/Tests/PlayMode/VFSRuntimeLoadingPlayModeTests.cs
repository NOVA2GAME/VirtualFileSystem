using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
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

        [SetUp]
        public void SetUp()
        {
            VirtualFileSystem.Shutdown();
            originalEditorBackendFactory = VirtualFileSystem.EditorBackendFactory;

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

            // 3. 运行时监控面板默认关闭（防正式包误按 F9 弹出）
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled, "未开启 EnableRuntimeMonitor 时默认不应激活热键监控。");
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);
            VirtualFileSystem.Shutdown();

            // 4. 开启 EnableRuntimeMonitor 后允许激活与开关，Shutdown 自动销毁
            await VirtualFileSystem.InitAsync(new VFSInitOptions
            {
                PlayMode = VFSPlayMode.Standalone,
                EnableRuntimeMonitor = true,
                MonitorToggleKey = KeyCode.F9
            });
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible, "开启监控功能后初始应隐藏（零 OnGUI 开销），按 F9 或 Show() 才展示。");
            VFSRuntimeMonitor.Show();
            Assert.IsTrue(VFSRuntimeMonitor.IsVisible);
            VFSRuntimeMonitor.Hide();
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);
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
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckMultiPathCoinAsync();
            await VFSValidationCases.CheckPrefabsChainCycleAndShadersAsync();
        });

        [UnityTest]
        public IEnumerator SubAsset_SingleAndAll_SyncAndAsync_WithTryGet() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckSubAssetsSingleAndAllAsync();
        });

        [UnityTest]
        public IEnumerator PrefabInstantiate_SyncAsyncCancel_AndActiveCloneSelfHealing() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckManagedInstantiateAndCloneSelfHealAsync("TestVFS/Hero");
        });

        [UnityTest]
        public IEnumerator RawFile_UnifiedHandle_FilePath_Stream_AndOptInMemoryCache() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckRawFilesAsync();
        });

        [UnityTest]
        public IEnumerator Scene_SyncAdditive_AsyncAllowSceneActivation_Cancel_AndAutoReleaseOnUnload() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckScenesAllowActivationAndAutoReleaseAsync();
        });

        [UnityTest]
        public IEnumerator ConcurrentAsyncLoad_SharedTask_AndSingleConsumerCancelIsolation() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckConcurrentAsyncLoadAndCancelIsolationAsync("TestVFS/Boss");
        });

        [UnityTest]
        public IEnumerator SyncTakeover_OfInFlightLocalAsyncLoad_SucceedsWithoutDuplicateBundleError() => UniTask.ToCoroutine(async () =>
        {
            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
            await VFSValidationCases.CheckSyncTakeoverOfInFlightAsyncLoadAsync("TestVFS/Hero");
        });

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator EditorAssetDatabaseBackend_ParitySmokeTest() => UniTask.ToCoroutine(async () =>
        {
            Assert.IsNotNull(VirtualFileSystem.EditorSimulationBackendFactory, "Editor 模拟后端工厂未注册。");
            VirtualFileSystem.EditorBackendFactory = VirtualFileSystem.EditorSimulationBackendFactory;

            await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);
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
    }
}
