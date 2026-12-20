using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 实景演示与独立真机（Windows .exe）验收启动器：
    /// - 直接复用 VFSValidationCases 的 9 项单一真相源验证用例，保证与 Editor PlayMode 回归完全同路径；
    /// - 真机模式下自动输出 Reports/&lt;timestamp&gt;/Summary.txt 与 Report.json；
    /// - 支持命令行 --vfs-quit（跑完按通过/失败返回退出码 0/1），默认保持运行并开启 F9 游戏内 VFSRuntimeMonitor。
    /// </summary>
    public sealed class VFSTestBoot : MonoBehaviour
    {
        [Serializable]
        private sealed class CheckItem
        {
            public string Name;
            public bool Passed;
            public string Detail;
        }

        [Serializable]
        private sealed class ValidationReport
        {
            public string UnityVersion;
            public string Platform;
            public bool IsEditor;
            public string Backend;
            public string ManifestVersion;
            public string StartedUtc;
            public string FinishedUtc;
            public bool Passed;
            public List<CheckItem> Checks = new List<CheckItem>();
        }

        // 场景只序列化 GUID 和名称，不能在这里添加测试内容的 Unity 强引用。
        public VFSAssetReference<GameObject>[] Prefabs;
        public VFSAssetReference<Sprite>[] Slices;
        public VFSSceneReference[] Levels;
        public VFSRawReference Config;
        public VFSRawReference Blob;
        public string CoinPathA = "TestVFS/CoinsA/Common_Coin";
        public string CoinPathB = "TestVFS/CoinsB/Common_Coin";
        public Image SpriteDisplay;

        private readonly List<Action> releases = new List<Action>();
        private readonly List<GameObject> instances = new List<GameObject>();
        private CancellationTokenSource lifetime;
        private bool ownsVfs;
        private ValidationReport report;
        private string statusBanner = "VFS Validation: Running...";
        private bool bannerPassed;
        private bool bannerFinished;

        private async UniTaskVoid Start()
        {
            if (Application.isEditor)
            {
                bannerFinished = true;
                bannerPassed = false;
                statusBanner = "VFS_TestBoot 仅限独立真机 Player 运行 | 请使用菜单 VFS/构建真机验证 Player 或 Test Runner";
                Debug.LogError("[VFS 真机验收] VFS_TestBoot 为独立真机 Player 专用验收场景，不支持在 Unity Editor 内直接播放。请通过菜单「VFS/构建真机验证 Player」打包真机验证，编辑器日常回归请使用 Test Runner（EditMode / PlayMode）。");
                return;
            }

            lifetime = new CancellationTokenSource();
            CancellationToken ct = lifetime.Token;
            bool quitAfterRun = Array.IndexOf(Environment.GetCommandLineArgs(), "--vfs-quit") >= 0;

            report = new ValidationReport
            {
                UnityVersion = Application.unityVersion,
                Platform = VFSPaths.CurrentPlatform.ToString(),
                IsEditor = Application.isEditor,
                StartedUtc = DateTime.UtcNow.ToString("O")
            };

            try
            {
                if (!VirtualFileSystem.IsInitialized)
                {
                    ownsVfs = true;
                    await VirtualFileSystem.InitAsync(new VFSInitOptions
                    {
                        PlayMode = VFSPlayMode.Standalone,
                        EnableRuntimeMonitor = true,
                        MonitorToggleKey = KeyCode.F9,
                        LogLoadErrors = false
                    }, ct);
                }
                ct.ThrowIfCancellationRequested();

                VFSRuntimeSnapshot initSnap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                report.Backend = initSnap.BackendName;
                report.ManifestVersion = VirtualFileSystem.CurrentManifestVersion;
                Debug.Log($"[VFS 真机验收] 后端={report.Backend} | 版本={report.ManifestVersion} | 平台={report.Platform}");

                // 注意顺序：先在资产未驻留时验证“同步接管在途异步加载”“并发取消隔离”与“托管实例化及在途取消”，
                // 再加载并保留实景预览对象（避免预加载驻留命中内存快路径而跳过在途异步路径）。
                await RunCheckAsync("01_QueriesAndPrefix", () =>
                {
                    VFSValidationCases.CheckQueriesAndPrefix();
                    return UniTask.CompletedTask;
                }, ct);

                await RunCheckAsync("02_SyncTakeoverOfInFlightAsyncLoad",
                    () => VFSValidationCases.CheckSyncTakeoverOfInFlightAsyncLoadAsync("TestVFS/Hero", ct), ct);

                await RunCheckAsync("03_ConcurrentAsyncLoadAndCancelIsolation",
                    () => VFSValidationCases.CheckConcurrentAsyncLoadAndCancelIsolationAsync("TestVFS/Boss", ct), ct);

                await RunCheckAsync("04_ManagedInstantiateAndCloneSelfHeal",
                    () => VFSValidationCases.CheckManagedInstantiateAndCloneSelfHealAsync("TestVFS/Weapon", ct), ct);

                await RunCheckAsync("05_PrefabsChainCycleAndShaders",
                    () => VFSValidationCases.CheckPrefabsChainCycleAndShadersAsync(Prefabs, instances, releases, ct), ct);

                await RunCheckAsync("06_MultiPathZeroRedundancy",
                    () => VFSValidationCases.CheckMultiPathCoinAsync(CoinPathA, CoinPathB, ct), ct);

                await RunCheckAsync("07_SubAssetsSingleAndAll",
                    () => VFSValidationCases.CheckSubAssetsSingleAndAllAsync(
                        Slices,
                        sprite =>
                        {
                            if (SpriteDisplay != null)
                            {
                                SpriteDisplay.sprite = sprite;
                                SpriteDisplay.enabled = true;
                            }
                        },
                        releases,
                        ct), ct);

                await RunCheckAsync("08_RawFilePathStreamAndOptInCache",
                    () => VFSValidationCases.CheckRawFilesAsync(Config, Blob, ct), ct);

                await RunCheckAsync("09_ScenesAllowActivationAndAutoRelease",
                    () => VFSValidationCases.CheckScenesAllowActivationAndAutoReleaseAsync(Levels, ct), ct);

                report.Passed = report.Checks.All(c => c.Passed);
                report.FinishedUtc = DateTime.UtcNow.ToString("O");

                WritePlayerReportIfStandalone();

                int passedCount = report.Checks.Count(c => c.Passed);
                bannerPassed = report.Passed;
                bannerFinished = true;
                statusBanner = report.Passed
                    ? $"VFS Validation PASS ({passedCount}/{report.Checks.Count}) | Backend: {report.Backend} | Ver: {report.ManifestVersion} | Press F9: Monitor"
                    : $"VFS Validation FAIL ({passedCount}/{report.Checks.Count}) | Check Summary.txt / Console | Press F9: Monitor";

                if (report.Passed)
                    Debug.Log($"[VFS 测试] 全部通过 ({passedCount}/{report.Checks.Count})！按 F9 可打开游戏内 VFSRuntimeMonitor。");
                else
                    Debug.LogError($"[VFS 测试] 存在失败项 ({passedCount}/{report.Checks.Count})，请查看日志或报告。");

                if (quitAfterRun)
                {
                    await ReleaseAsync();
                    Application.Quit(report.Passed ? 0 : 1);
                    return;
                }

                await UniTask.WaitUntilCanceled(ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                report.Passed = false;
                report.FinishedUtc = DateTime.UtcNow.ToString("O");
                report.Checks.Add(new CheckItem { Name = "Fatal", Passed = false, Detail = exception.ToString() });
                WritePlayerReportIfStandalone();
                bannerPassed = false;
                bannerFinished = true;
                statusBanner = $"VFS Validation FATAL: {exception.Message}";
                Debug.LogError($"[VFS 测试] 失败：{exception}");

                if (quitAfterRun)
                {
                    await ReleaseAsync();
                    Application.Quit(1);
                    return;
                }
            }
            finally
            {
                if (!quitAfterRun)
                    await ReleaseAsync();
                lifetime?.Dispose();
                lifetime = null;
            }
        }

        private async UniTask RunCheckAsync(string name, Func<UniTask> action, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await action();
                report.Checks.Add(new CheckItem { Name = name, Passed = true, Detail = "OK" });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Checks.Add(new CheckItem { Name = name, Passed = false, Detail = ex.Message });
                Debug.LogError($"[VFS 测试] 检查项 {name} 失败: {ex.Message}");
            }
        }

        private void WritePlayerReportIfStandalone()
        {
            if (Application.isEditor)
                return;

            try
            {
                string appDir = Path.GetDirectoryName(Application.dataPath) ?? Application.persistentDataPath;
                string reportsRoot = Path.Combine(appDir, "Reports");
                string dir = Path.Combine(reportsRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                Directory.CreateDirectory(dir);

                File.WriteAllText(Path.Combine(dir, "Report.json"), JsonUtility.ToJson(report, true), new UTF8Encoding(false));

                var sb = new StringBuilder();
                sb.AppendLine($"Nova VFS 真机验收结果: {(report.Passed ? "PASS" : "FAIL")}");
                sb.AppendLine($"通过项: {report.Checks.Count(c => c.Passed)}/{report.Checks.Count}");
                sb.AppendLine($"Unity: {report.UnityVersion} | Platform: {report.Platform} | Backend: {report.Backend} | Manifest: {report.ManifestVersion}");
                sb.AppendLine($"Started: {report.StartedUtc} | Finished: {report.FinishedUtc}");
                for (int i = 0; i < report.Checks.Count; i++)
                {
                    CheckItem c = report.Checks[i];
                    sb.AppendLine($"  [{(c.Passed ? "PASS" : "FAIL")}] {c.Name} - {c.Detail}");
                }

                File.WriteAllText(Path.Combine(dir, "Summary.txt"), sb.ToString(), new UTF8Encoding(true));
                File.WriteAllText(Path.Combine(reportsRoot, "Latest.txt"), dir, new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VFS 真机验收] 写出报告失败: {ex.Message}");
            }
        }

        private void OnGUI()
        {
            if (VFSRuntimeMonitor.IsVisible)
                return;

            Color prev = GUI.color;
            if (bannerFinished)
                GUI.color = bannerPassed ? new Color(0.55f, 1f, 0.55f, 1f) : new Color(1f, 0.45f, 0.45f, 1f);
            GUI.Box(new Rect(12f, 12f, Mathf.Min(Screen.width - 24f, 760f), 26f), statusBanner);
            GUI.color = prev;
        }

        private void OnDestroy() => lifetime?.Cancel();

        private async UniTask ReleaseAsync()
        {
            try
            {
                if (SpriteDisplay != null)
                    SpriteDisplay.sprite = null;
                foreach (GameObject instance in instances)
                {
                    if (instance != null)
                        Destroy(instance);
                }
                instances.Clear();
                if (Application.isPlaying)
                    await UniTask.Yield();
            }
            finally
            {
                for (int i = releases.Count - 1; i >= 0; i--)
                    releases[i]();
                releases.Clear();
                if (ownsVfs)
                    VirtualFileSystem.Shutdown();
            }
        }
    }
}
