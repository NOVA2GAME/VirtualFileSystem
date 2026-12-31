using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// 虚拟文件系统唯一对外静态入口（仿 Unity 原生风格 + VFSAssetReference 弱引用）。
    /// </summary>
    public static class VirtualFileSystem
    {
        private static IVFSBackend activeBackend;
        private static IVFSBackend initializingBackend;
        private static bool isInitializing;
        private static CancellationTokenSource initCts;
        private static bool logLoadErrors;
        private static float idleUnloadDelaySeconds;

        /// <summary>
        /// Editor 层可选注入后端工厂（返回 null 时自动使用真实 RuntimeBundleBackend）。
        /// </summary>
        internal static Func<IVFSBackend> EditorBackendFactory { get; set; }

        /// <summary>
        /// Editor 层模拟后端工厂（仅供 PlayMode 双后端一致性测试强制切入 EditorAssetDatabaseBackend）。
        /// </summary>
        internal static Func<IVFSBackend> EditorSimulationBackendFactory { get; set; }

        /// <summary>
        /// 自动化测试可注入自定义文件存储。
        /// </summary>
        internal static Func<IFileStorage> CustomStorageFactory { get; set; }

        public static bool IsInitialized => activeBackend != null;
        public static VFSPlayMode CurrentPlayMode => activeBackend != null ? activeBackend.PlayMode : VFSPlayMode.Standalone;
        public static bool IsFallbackOffline => activeBackend != null && activeBackend.IsFallbackOffline;
        public static string CurrentManifestVersion => activeBackend?.Manifest?.Version ?? string.Empty;
        public static bool LogLoadErrors
        {
            get => logLoadErrors;
            set => logLoadErrors = value;
        }

        /// <summary>
        /// 运行期动态读取或调整 0 引用包空闲自动卸载延迟（秒）：大于 0 自动启用内置轮询驱动，&lt;= 0 关闭自动回收。
        /// </summary>
        public static float IdleUnloadDelaySeconds
        {
            get => idleUnloadDelaySeconds;
            set => SetIdleUnloadDelay(value);
        }

        private static IVFSBackend Backend =>
            activeBackend ?? throw new InvalidOperationException("请先调用 VirtualFileSystem.InitAsync 完成初始化。");

        // =====================================================================
        // 初始化与常驻着色器包
        // =====================================================================

        /// <summary>
        /// VFS 唯一公开启动入口：
        /// - 真实后端自动从 StreamingAssets/Nova/vfs_config.xml 读取启动配置（缺失或配置非法时立即抛出明确异常）；
        /// - Editor 模拟后端（AssetDatabase）专注零打包开发，直接初始化而不依赖随包配置文件；
        /// - 重复调用时：若已完成初始化，打印 Warning 并安全忽略返回；若前一次初始化仍在进行中，抛出 InvalidOperationException。
        /// </summary>
        /// <param name="onWeakOnlineUpdateAsync">可选的 WeakOnline 启动热更进度 UI 回调（配置为 Standalone / Online 时不会触发）。</param>
        /// <param name="ct">取消令牌。</param>
        public static async UniTask InitAsync(
            Func<VFSDownloadHandle, UniTask> onWeakOnlineUpdateAsync = null,
            CancellationToken ct = default)
        {
            if (activeBackend != null)
            {
                Debug.LogWarning("[VFS] VirtualFileSystem 已完成初始化，本次重复调用 InitAsync 已安全忽略。如需重新初始化请先调用 VirtualFileSystem.Shutdown()。");
                return;
            }
            if (isInitializing)
                throw new InvalidOperationException("VirtualFileSystem 正在初始化中，禁止并发重复调用 InitAsync。");

            isInitializing = true;
            initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            IVFSBackend pending = null;
            bool monitorEnabledBeforeInit = VFSRuntimeMonitor.IsEnabled;

            try
            {
                VFSInitOptions options;
#if UNITY_EDITOR
                pending = EditorBackendFactory != null ? EditorBackendFactory() : null;
#endif
                if (pending != null)
                {
                    // Editor 模拟后端（AssetDatabase）不依赖随包配置文件，保证日常内容开发零阻力启动
                    options = VFSBootConfig.CreateDefault().ToInitOptions(onWeakOnlineUpdateAsync);
                }
                else
                {
                    VFSBootConfig bootConfig = await VFSBootConfigLoader.LoadAsync(initCts.Token);
                    options = bootConfig.ToInitOptions(onWeakOnlineUpdateAsync, VFSPaths.BootConfigFilePath);
                    IFileStorage storage = CustomStorageFactory != null ? CustomStorageFactory() : new WindowsFileStorage();
                    pending = new RuntimeBundleBackend(storage);
                }

                await CompleteInitializationAsync(pending, options, initCts.Token);
            }
            catch (Exception ex)
            {
                VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Error, "Init", $"初始化失败: {ex.Message}");
                initializingBackend = null;
                pending?.Shutdown();
                logLoadErrors = false;
                idleUnloadDelaySeconds = 0f;
                if (!monitorEnabledBeforeInit)
                    VFSRuntimeMonitor.Shutdown();
                throw;
            }
            finally
            {
                initializingBackend = null;
                initCts?.Dispose();
                initCts = null;
                isInitializing = false;
            }
        }

        /// <summary>
        /// 内部初始化入口（仅供自动化测试直接注入 VFSInitOptions 与 Mock 远端文件源）。
        /// </summary>
        internal static async UniTask InitAsync(
            VFSInitOptions options,
            CancellationToken ct = default)
        {
            if (activeBackend != null)
            {
                Debug.LogWarning("[VFS] VirtualFileSystem 已完成初始化，本次重复调用 InitAsync 已安全忽略。如需重新初始化请先调用 VirtualFileSystem.Shutdown()。");
                return;
            }
            if (isInitializing)
                throw new InvalidOperationException("VirtualFileSystem 正在初始化中，禁止并发重复调用 InitAsync。");
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (!Enum.IsDefined(typeof(VFSPlayMode), options.PlayMode))
                throw new ArgumentOutOfRangeException(nameof(options.PlayMode));
            if (options.PlayMode != VFSPlayMode.Standalone && options.RemoteFileSource == null)
                throw new ArgumentNullException(nameof(options.RemoteFileSource), "Online 和 WeakOnline 模式必须注入 IRemoteFileSource。");

            isInitializing = true;
            initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            IVFSBackend pending = null;
            bool monitorEnabledBeforeInit = VFSRuntimeMonitor.IsEnabled;

            try
            {
#if UNITY_EDITOR
                pending = EditorBackendFactory != null ? EditorBackendFactory() : null;
#endif
                if (pending == null)
                {
                    IFileStorage storage = CustomStorageFactory != null ? CustomStorageFactory() : new WindowsFileStorage();
                    pending = new RuntimeBundleBackend(storage);
                }

                await CompleteInitializationAsync(pending, options, initCts.Token);
            }
            catch (Exception ex)
            {
                VFSDiagnosticsTracker.RecordEvent(VFSDiagnosticEventLevel.Error, "Init", $"初始化失败: {ex.Message}");
                initializingBackend = null;
                pending?.Shutdown();
                logLoadErrors = false;
                idleUnloadDelaySeconds = 0f;
                if (!monitorEnabledBeforeInit)
                    VFSRuntimeMonitor.Shutdown();
                throw;
            }
            finally
            {
                initializingBackend = null;
                initCts?.Dispose();
                initCts = null;
                isInitializing = false;
            }
        }

        private static async UniTask CompleteInitializationAsync(
            IVFSBackend pending,
            VFSInitOptions options,
            CancellationToken ct)
        {
            logLoadErrors = options.LogLoadErrors;
            idleUnloadDelaySeconds = Math.Max(0f, options.IdleUnloadDelaySeconds);
            initializingBackend = pending;

            // 前置激活诊断与监控：确保初始化阶段的 WeakOnline 热更、回退与常驻包加载从第 0 帧即被记录
            if (options.EnableRuntimeMonitor && !VFSRuntimeMonitor.IsEnabled)
                VFSRuntimeMonitor.Configure(true);

            float startRealtime = Time.realtimeSinceStartup;
            VFSDiagnosticsTracker.RecordEvent(
                VFSDiagnosticEventLevel.Info,
                "Init",
                $"开始初始化 ({pending.BackendName}, Mode={options.PlayMode})");

            await pending.InitializeAsync(options, ct);
            activeBackend = pending;
            initializingBackend = null;

            float elapsedMs = Math.Max(0f, (Time.realtimeSinceStartup - startRealtime) * 1000f);
            string fallbackNote = pending.IsFallbackOffline ? " [FallbackOffline]" : string.Empty;
            VFSDiagnosticsTracker.RecordEvent(
                pending.IsFallbackOffline ? VFSDiagnosticEventLevel.Warning : VFSDiagnosticEventLevel.Info,
                "Init",
                $"初始化完成: {pending.BackendName} / {pending.PlayMode}{fallbackNote} / Ver={pending.Manifest?.Version ?? "-"} ({elapsedMs:0} ms)");
        }

        /// <summary>
        /// 手动预加载并可选预热常驻着色器包（适用于 InitOptions.AutoLoadResidentShaders = false 的高级启动流）。
        /// </summary>
        public static UniTask PreloadResidentShadersAsync(bool warmUpVariants = true, CancellationToken ct = default) =>
            Backend.PreloadResidentShadersAsync(warmUpVariants, ct);

        // =====================================================================
        // 存在性、本地就绪查询与虚拟目录枚举
        // =====================================================================

        public static bool Contains(string vfsPath) =>
            activeBackend != null && activeBackend.TryResolveAllAssetsByPath(vfsPath, null);

        public static bool Contains(VFSAssetReference reference)
        {
            if (activeBackend == null || reference == null || !reference.IsValid)
                return false;
            if (reference is VFSRawReference)
                return activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: true, out _);
            if (reference is VFSSceneReference)
                return activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out VFSAssetInfo sceneInfo) &&
                       sceneInfo.Kind == VFSAssetKind.Scene;
            return activeBackend.TryResolveAnyAssetByGuid(reference.Guid, out _);
        }

        public static bool Contains<T>(VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            activeBackend != null && reference != null && reference.IsValid &&
            activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out _);

        public static bool IsLocallyReady(string vfsPath)
        {
            if (activeBackend == null)
                return false;
            var matched = new List<VFSAssetInfo>(2);
            if (!activeBackend.TryResolveAllAssetsByPath(vfsPath, matched))
                return false;
            for (int i = 0; i < matched.Count; i++)
            {
                if (!activeBackend.IsLocallyReady(matched[i]))
                    return false;
            }
            return true;
        }

        public static bool IsLocallyReady(VFSAssetReference reference)
        {
            if (activeBackend == null || reference == null || !reference.IsValid)
                return false;
            if (reference is VFSRawReference)
                return activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: true, out VFSAssetInfo rawInfo) &&
                       activeBackend.IsLocallyReady(rawInfo);
            if (reference is VFSSceneReference)
                return activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out VFSAssetInfo sceneInfo) &&
                       sceneInfo.Kind == VFSAssetKind.Scene &&
                       activeBackend.IsLocallyReady(sceneInfo);
            return activeBackend.TryResolveAnyAssetByGuid(reference.Guid, out VFSAssetInfo info) &&
                   activeBackend.IsLocallyReady(info);
        }

        public static bool IsLocallyReady<T>(VFSAssetReference<T> reference) where T : UnityEngine.Object =>
            activeBackend != null &&
            reference != null &&
            reference.IsValid &&
            activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out VFSAssetInfo info) &&
            activeBackend.IsLocallyReady(info);

        /// <summary>
        /// 检查指定虚拟目录/磁盘前缀下的全部资产及其依赖包是否均已在本地就绪。
        /// 未初始化或前缀下未匹配到任何资产时返回 false（避免拼写错误被误判为就绪）。
        /// </summary>
        public static bool IsLocallyReadyByPrefix(string vfsFolderPrefix, bool recursive = true)
        {
            if (activeBackend?.Manifest == null)
                return false;

            List<VFSAssetInfo> matched = activeBackend.Manifest.GetAssetsByPrefix(vfsFolderPrefix, recursive);
            if (matched.Count == 0)
                return false;

            var checkedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < matched.Count; i++)
            {
                VFSAssetInfo info = matched[i];
                if (!string.IsNullOrEmpty(info.PackageName) && !checkedPackages.Add(info.PackageName))
                    continue;

                if (!activeBackend.IsLocallyReady(info))
                    return false;
            }

            return true;
        }

        public static IReadOnlyList<string> GetAssetPaths(string vfsFolderPrefix, bool recursive = true)
        {
            if (activeBackend?.Manifest == null)
                return Array.Empty<string>();
            return activeBackend.Manifest.GetAssetPathsByPrefix(vfsFolderPrefix, recursive);
        }

        // =====================================================================
        // 普通资源与子资产加载（路径 + VFSAssetReference 重载，均实现 IDisposable）
        // =====================================================================

        public static AssetHandle LoadAsset(string vfsPath) =>
            LoadAsset(vfsPath, typeof(UnityEngine.Object));

        public static AssetHandle LoadAsset(string vfsPath, Type assetType)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetSync(typeError);
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetSync(error);
            return Backend.LoadAssetSync(info, resolvedType);
        }

        public static AssetHandle<T> LoadAsset<T>(string vfsPath) where T : UnityEngine.Object
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetSync<T>(error);
            return Backend.LoadAssetSync<T>(info);
        }

        public static AssetHandle<T> LoadAsset<T>(VFSAssetReference<T> reference) where T : UnityEngine.Object
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedAssetSync<T>(error);
            return Backend.LoadAssetSync<T>(info, reference.SubAssetName);
        }

        public static AssetHandle LoadAsset(VFSAssetReference reference) =>
            LoadAsset(reference, typeof(UnityEngine.Object));

        public static AssetHandle LoadAsset(VFSAssetReference reference, Type assetType)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetSync(typeError);
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedAssetSync(error);
            return Backend.LoadAssetSync(info, resolvedType, reference.SubAssetName);
        }

        public static AsyncAssetHandle LoadAssetAsync(string vfsPath) =>
            LoadAssetAsync(vfsPath, typeof(UnityEngine.Object));

        public static AsyncAssetHandle LoadAssetAsync(string vfsPath, Type assetType)
        {
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetAsync(typeError);
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetAsync(error);
            return Backend.LoadAssetAsync(info, resolvedType);
        }

        public static AsyncAssetHandle<T> LoadAssetAsync<T>(string vfsPath) where T : UnityEngine.Object
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetAsync<T>(error);
            return Backend.LoadAssetAsync<T>(info);
        }

        public static AsyncAssetHandle<T> LoadAssetAsync<T>(VFSAssetReference<T> reference) where T : UnityEngine.Object
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedAssetAsync<T>(error);
            return Backend.LoadAssetAsync<T>(info, reference.SubAssetName);
        }

        public static AsyncAssetHandle LoadAssetAsync(VFSAssetReference reference) =>
            LoadAssetAsync(reference, typeof(UnityEngine.Object));

        public static AsyncAssetHandle LoadAssetAsync(VFSAssetReference reference, Type assetType)
        {
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetAsync(typeError);
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedAssetAsync(error);
            return Backend.LoadAssetAsync(info, resolvedType, reference.SubAssetName);
        }

        public static AssetHandle LoadSubAsset(string vfsPath, string subAssetName, Type assetType = null)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetSync(typeError);
            if (string.IsNullOrWhiteSpace(subAssetName))
                return FailedAssetSync("子资产名称不能为空。");
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetSync(error);
            return Backend.LoadAssetSync(info, resolvedType, subAssetName.Trim());
        }

        public static AssetHandle<T> LoadSubAsset<T>(string vfsPath, string subAssetName) where T : UnityEngine.Object
        {
            ThrowIfSyncLoadUnsupported();
            if (string.IsNullOrWhiteSpace(subAssetName))
                return FailedAssetSync<T>("子资产名称不能为空。");
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetSync<T>(error);
            return Backend.LoadAssetSync<T>(info, subAssetName.Trim());
        }

        public static AsyncAssetHandle LoadSubAssetAsync(string vfsPath, string subAssetName, Type assetType = null)
        {
            if (!TryNormalizeAssetType(assetType, out Type resolvedType, out string typeError))
                return FailedAssetAsync(typeError);
            if (string.IsNullOrWhiteSpace(subAssetName))
                return FailedAssetAsync("子资产名称不能为空。");
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetAsync(error);
            return Backend.LoadAssetAsync(info, resolvedType, subAssetName.Trim());
        }

        public static AsyncAssetHandle<T> LoadSubAssetAsync<T>(string vfsPath, string subAssetName) where T : UnityEngine.Object
        {
            if (string.IsNullOrWhiteSpace(subAssetName))
                return FailedAssetAsync<T>("子资产名称不能为空。");
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedAssetAsync<T>(error);
            return Backend.LoadAssetAsync<T>(info, subAssetName.Trim());
        }

        public static SubAssetsHandle<T> LoadAllSubAssets<T>(string vfsPath) where T : UnityEngine.Object
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedSubAssetsSync<T>(error);
            return Backend.LoadAllSubAssetsSync<T>(info);
        }

        public static SubAssetsHandle<T> LoadAllSubAssets<T>(VFSAssetReference reference) where T : UnityEngine.Object
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedSubAssetsSync<T>(error);
            return Backend.LoadAllSubAssetsSync<T>(info);
        }

        public static AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(string vfsPath) where T : UnityEngine.Object
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedSubAssetsAsync<T>(error);
            return Backend.LoadAllSubAssetsAsync<T>(info);
        }

        public static AsyncSubAssetsHandle<T> LoadAllSubAssetsAsync<T>(VFSAssetReference reference) where T : UnityEngine.Object
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedSubAssetsAsync<T>(error);
            return Backend.LoadAllSubAssetsAsync<T>(info);
        }

        // =====================================================================
        // 预制体托管实例化（同步 + 异步；Destroy 或 ReleaseInstance 自动归还计数）
        // =====================================================================

        public static GameObject Instantiate(string vfsPath, Transform parent = null, bool worldPositionStays = false)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateSyncCore(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static GameObject Instantiate(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateSyncCore(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static GameObject Instantiate(VFSAssetReference<GameObject> reference, Transform parent = null, bool worldPositionStays = false)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateSyncCore(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static GameObject Instantiate(VFSAssetReference<GameObject> reference, Vector3 position, Quaternion rotation, Transform parent = null)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateSyncCore(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static T Instantiate<T>(string vfsPath, Transform parent = null, bool worldPositionStays = false) where T : Component
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateComponentSyncCore<T>(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static T Instantiate<T>(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null) where T : Component
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateComponentSyncCore<T>(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static T Instantiate<T>(VFSAssetReference<T> reference, Transform parent = null, bool worldPositionStays = false) where T : Component
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateComponentSyncCore<T>(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static T Instantiate<T>(VFSAssetReference<T> reference, Vector3 position, Quaternion rotation, Transform parent = null) where T : Component
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
            {
                LogLoadErrorIfEnabled(error);
                return null;
            }
            return InstantiateComponentSyncCore<T>(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static AsyncInstantiateHandle InstantiateAsync(string vfsPath, Transform parent = null, bool worldPositionStays = false)
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync(error);
            return InstantiateAsyncCore(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static AsyncInstantiateHandle InstantiateAsync(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync(error);
            return InstantiateAsyncCore(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static AsyncInstantiateHandle InstantiateAsync(VFSAssetReference<GameObject> reference, Transform parent = null, bool worldPositionStays = false)
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync(error);
            return InstantiateAsyncCore(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static AsyncInstantiateHandle InstantiateAsync(VFSAssetReference<GameObject> reference, Vector3 position, Quaternion rotation, Transform parent = null)
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync(error);
            return InstantiateAsyncCore(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(string vfsPath, Transform parent = null, bool worldPositionStays = false) where T : Component
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync<T>(error);
            return InstantiateComponentAsyncCore<T>(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null) where T : Component
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync<T>(error);
            return InstantiateComponentAsyncCore<T>(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(VFSAssetReference<T> reference, Transform parent = null, bool worldPositionStays = false) where T : Component
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync<T>(error);
            return InstantiateComponentAsyncCore<T>(info, parent, worldPositionStays, hasPose: false, default, Quaternion.identity);
        }

        public static AsyncInstantiateHandle<T> InstantiateAsync<T>(VFSAssetReference<T> reference, Vector3 position, Quaternion rotation, Transform parent = null) where T : Component
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedInstantiateAsync<T>(error);
            return InstantiateComponentAsyncCore<T>(info, parent, worldPositionStays: false, hasPose: true, position, rotation);
        }

        /// <summary>
        /// 释放并销毁由 VirtualFileSystem.Instantiate / InstantiateAsync 产出的实例（亦可直接调用 UnityEngine.Object.Destroy）。
        /// </summary>
        public static void ReleaseInstance(GameObject instance)
        {
            if (instance == null)
                return;

            if (instance.TryGetComponent(out VFSInstanceReleaser releaser))
                releaser.ReleaseImmediately();

            if (Application.isPlaying)
                UnityEngine.Object.Destroy(instance);
            else
                UnityEngine.Object.DestroyImmediate(instance);
        }

        /// <summary>
        /// 释放并销毁由 VirtualFileSystem.Instantiate&lt;T&gt; / InstantiateAsync&lt;T&gt; 产出的组件所属根物体。
        /// </summary>
        public static void ReleaseInstance(Component instance)
        {
            if (instance != null)
                ReleaseInstance(instance.gameObject);
        }

        // =====================================================================
        // Raw 原始文件统一加载（路径 + VFSRawReference 重载）
        // =====================================================================

        public static RawAssetHandle LoadRawFile(string vfsPath)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, rawFile: true, out VFSAssetInfo info, out string error))
                return FailedRawSync(error);
            return Backend.LoadRawFileSync(info);
        }

        public static RawAssetHandle LoadRawFile(VFSRawReference reference)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedRawSync(error);
            return Backend.LoadRawFileSync(info);
        }

        public static AsyncRawAssetHandle LoadRawFileAsync(string vfsPath)
        {
            if (!TryResolveByPath(vfsPath, rawFile: true, out VFSAssetInfo info, out string error))
                return FailedRawAsync(error);
            return Backend.LoadRawFileAsync(info);
        }

        public static AsyncRawAssetHandle LoadRawFileAsync(VFSRawReference reference)
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedRawAsync(error);
            return Backend.LoadRawFileAsync(info);
        }

        // =====================================================================
        // 场景加载（原生 allowSceneActivation 语义，释放全由 SceneManager.sceneUnloaded 自动接管）
        // =====================================================================

        public static SceneHandle LoadScene(string vfsPath, LoadSceneMode mode = LoadSceneMode.Single) =>
            LoadScene(vfsPath, new LoadSceneParameters(mode));

        public static SceneHandle LoadScene(string vfsPath, LoadSceneParameters parameters)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedSceneSync(error);
            return Backend.LoadSceneSync(info, parameters);
        }

        public static SceneHandle LoadScene(VFSSceneReference reference, LoadSceneMode mode = LoadSceneMode.Single) =>
            LoadScene(reference, new LoadSceneParameters(mode));

        public static SceneHandle LoadScene(VFSSceneReference reference, LoadSceneParameters parameters)
        {
            ThrowIfSyncLoadUnsupported();
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedSceneSync(error);
            return Backend.LoadSceneSync(info, parameters);
        }

        /// <summary>
        /// 异步加载场景（支持原生 allowSceneActivation 挂起语义，卸载由 SceneManager.sceneUnloaded 自动回收包计数）。
        /// 注意取消契约：在依赖包加载阶段调用 Cancel() 会直接中止加载；一旦进入 Unity 原生 SceneManager.LoadSceneAsync 阶段，
        /// Additive 模式会在放行激活后自动卸载，而 Single 模式受限于 Unity 引擎不可中止原生切场景，Cancel() 会将句柄置为 Canceled 并放行激活以避免阻塞异步场景队列，但无法阻止该 Single 场景最终激活。
        /// </summary>
        public static AsyncSceneHandle LoadSceneAsync(
            string vfsPath,
            LoadSceneMode mode = LoadSceneMode.Single,
            bool allowSceneActivation = true,
            LocalPhysicsMode physicsMode = LocalPhysicsMode.None)
        {
            if (!TryResolveByPath(vfsPath, out VFSAssetInfo info, out string error))
                return FailedSceneAsync(error);
            return Backend.LoadSceneAsync(info, new LoadSceneParameters(mode, physicsMode), allowSceneActivation);
        }

        /// <summary>
        /// 按弱引用异步加载场景；Cancel() 取消契约与路径重载一致（Single 模式进入 Unity 原生阶段后仅解锁队列，无法阻止场景激活）。
        /// </summary>
        public static AsyncSceneHandle LoadSceneAsync(
            VFSSceneReference reference,
            LoadSceneMode mode = LoadSceneMode.Single,
            bool allowSceneActivation = true,
            LocalPhysicsMode physicsMode = LocalPhysicsMode.None)
        {
            if (!TryResolveByRef(reference, out VFSAssetInfo info, out string error))
                return FailedSceneAsync(error);
            return Backend.LoadSceneAsync(info, new LoadSceneParameters(mode, physicsMode), allowSceneActivation);
        }

        // =====================================================================
        // 预下载、内存回收、缓存运维与监控快照
        // =====================================================================

        public static VFSDownloadHandle CreateDownload(string vfsPath)
        {
            var matched = new List<VFSAssetInfo>(2);
            if (!TryResolveAllByPath(vfsPath, matched, out string error))
                throw new KeyNotFoundException(error);
            return Backend.CreateDownload(matched);
        }

        public static VFSDownloadHandle CreateDownload(IEnumerable<string> vfsPaths)
        {
            var infos = new List<VFSAssetInfo>();
            if (vfsPaths != null)
            {
                foreach (string path in vfsPaths)
                {
                    if (!TryResolveAllByPath(path, infos, out string error))
                        throw new KeyNotFoundException(error);
                }
            }
            return Backend.CreateDownload(infos);
        }

        public static VFSDownloadHandle CreateDownload(VFSAssetReference reference)
        {
            if (!TryResolveForDownload(reference, out VFSAssetInfo info, out string error))
                throw new KeyNotFoundException(error);
            return Backend.CreateDownload(new[] { info });
        }

        public static VFSDownloadHandle CreateDownload(IEnumerable<VFSAssetReference> references)
        {
            var infos = new List<VFSAssetInfo>();
            if (references != null)
            {
                foreach (VFSAssetReference reference in references)
                {
                    if (!TryResolveForDownload(reference, out VFSAssetInfo info, out string error))
                        throw new KeyNotFoundException(error);
                    infos.Add(info);
                }
            }
            return Backend.CreateDownload(infos);
        }

        public static VFSDownloadHandle CreateDownloadByPrefix(string vfsFolderPrefix, bool recursive = true)
        {
            VFSManifest manifest = Backend.Manifest;
            List<VFSAssetInfo> matched = manifest != null
                ? manifest.GetAssetsByPrefix(vfsFolderPrefix, recursive)
                : new List<VFSAssetInfo>();
            return Backend.CreateDownload(matched);
        }

        public static VFSDownloadHandle CreateDownloadAll() => Backend.CreateDownloadAll();

        public static UniTask UnloadUnusedAsync(bool unloadUnityUnusedAssets = false) =>
            Backend.UnloadUnusedAsync(unloadUnityUnusedAssets);

        /// <summary>
        /// 运行期动态调整 0 引用包空闲自动卸载延迟（秒）：大于 0 自动启动内置轮询驱动，&lt;= 0 自动停止。
        /// </summary>
        public static void SetIdleUnloadDelay(float delaySeconds)
        {
            float clamped = float.IsNaN(delaySeconds) || float.IsInfinity(delaySeconds)
                ? 0f
                : Math.Max(0f, delaySeconds);
            idleUnloadDelaySeconds = clamped;
            if (activeBackend is RuntimeBundleBackend runtime)
                runtime.IdleUnloadDelaySeconds = clamped;
        }

        /// <summary>
        /// 立即手动执行一次空闲卸载检查（通常无需调用，IdleUnloadDelaySeconds &gt; 0 时框架已内置自动驱动）。
        /// </summary>
        public static void TickIdleUnload()
        {
            activeBackend?.TickIdleUnload(Time.realtimeSinceStartup);
        }

        public static ulong GetPersistentCacheSizeBytes() =>
            activeBackend != null ? activeBackend.GetPersistentCacheSizeBytes() : 0UL;

        /// <summary>
        /// 在后台线程异步刷新当前清单的本地磁盘覆盖率统计（随包 / 持久化 / 缺失 / 可清理空间），不阻塞主线程。
        /// </summary>
        public static UniTask<VFSDiskCoverageSnapshot> RefreshDiskCoverageAsync(CancellationToken ct = default) =>
            activeBackend != null ? activeBackend.RefreshDiskCoverageAsync(ct) : UniTask.FromResult(VFSDiskCoverageSnapshot.Empty);

        public static UniTask ClearUnusedCacheAsync() =>
            Backend.ClearUnusedCacheAsync();

        public static UniTask ClearAllCacheAsync() =>
            Backend.ClearAllCacheAsync();

        public static VFSRuntimeSnapshot CaptureDiagnosticsSnapshot()
        {
            if (activeBackend != null)
                return activeBackend.CaptureSnapshot();

            if (initializingBackend != null)
                return initializingBackend.CaptureSnapshot();

            return new VFSRuntimeSnapshot(
                isInitialized: false,
                backendName: "Uninitialized",
                playMode: VFSPlayMode.Standalone,
                appVersion: VFSPaths.CurrentAppVersion,
                manifestVersion: string.Empty,
                isFallbackOffline: false,
                idleUnloadDelaySeconds: idleUnloadDelaySeconds,
                isDiagnosticsActive: VFSDiagnosticsTracker.IsActive,
                hasBaseline: VFSDiagnosticsTracker.HasBaseline,
                packages: Array.Empty<VFSPackageSnapshot>(),
                assets: Array.Empty<VFSAssetSnapshot>(),
                scenes: Array.Empty<VFSSceneSnapshot>(),
                handles: VFSDiagnosticsTracker.CaptureHandleSnapshots(Time.realtimeSinceStartup),
                downloads: VFSDownloadStateSnapshot.Empty,
                diskCoverage: VFSDiskCoverageSnapshot.Empty,
                recentEvents: VFSDiagnosticsTracker.CaptureRecentEvents());
        }

        public static void Shutdown()
        {
            if (initCts != null && !initCts.IsCancellationRequested)
                initCts.Cancel();

            IVFSBackend current = activeBackend;
            activeBackend = null;
            initializingBackend = null;
            logLoadErrors = false;
            idleUnloadDelaySeconds = 0f;
            VFSRuntimeMonitor.Shutdown();
            VFSDiagnosticsTracker.ResetAll();
            current?.Shutdown();
        }

        // =====================================================================
        // 内部解析、实例化与日志辅助
        // =====================================================================

        internal static void LogLoadErrorIfEnabled(string error)
        {
            if (logLoadErrors && !string.IsNullOrEmpty(error))
                Debug.LogError($"[VFS] {error}");
        }

        private static void ThrowIfSyncLoadUnsupported()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            throw new NotSupportedException("WebGL 平台不支持同步资源加载 API，请改用对应的 Async 异步接口。");
#endif
        }

        internal static bool TryAcquireCloneLease(string guid, out HandleState state, out int generation)
        {
            if (activeBackend == null)
            {
                state = null;
                generation = 0;
                return false;
            }
            return activeBackend.TryAcquireCloneLease(guid, out state, out generation);
        }

        private static GameObject InstantiateSyncCore(
            VFSAssetInfo info,
            Transform parent,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation)
        {
            AssetHandle<GameObject> handle = Backend.LoadAssetSync<GameObject>(info);
            if (!handle.IsSucceed || handle.Asset == null)
            {
                handle.Release();
                return null;
            }

            GameObject instance = SpawnPrefabInstance(handle.Asset, parent, worldPositionStays, hasPose, position, rotation);
            if (instance == null)
            {
                handle.Release();
                return null;
            }

            AttachInstanceReleaser(instance, info.Guid, handle.state, handle.generation);
            return instance;
        }

        private static T InstantiateComponentSyncCore<T>(
            VFSAssetInfo info,
            Transform parent,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation) where T : Component
        {
            AssetHandle<GameObject> handle = Backend.LoadAssetSync<GameObject>(info);
            if (!handle.IsSucceed || handle.Asset == null)
            {
                handle.Release();
                return null;
            }

            if (handle.Asset.GetComponent<T>() == null)
            {
                string err = $"预制体 '{info.VfsPath}' 根节点未挂载组件 {typeof(T).Name}。";
                handle.Release();
                LogLoadErrorIfEnabled(err);
                return null;
            }

            GameObject instance = SpawnPrefabInstance(handle.Asset, parent, worldPositionStays, hasPose, position, rotation);
            if (instance == null)
            {
                handle.Release();
                return null;
            }

            T component = instance.GetComponent<T>();
            if (component == null)
            {
                handle.Release();
                if (Application.isPlaying)
                    UnityEngine.Object.Destroy(instance);
                else
                    UnityEngine.Object.DestroyImmediate(instance);
                LogLoadErrorIfEnabled($"预制体 '{info.VfsPath}' 实例化后未找到组件 {typeof(T).Name}。");
                return null;
            }

            AttachInstanceReleaser(instance, info.Guid, handle.state, handle.generation);
            return component;
        }

        private static AsyncInstantiateHandle InstantiateAsyncCore(
            VFSAssetInfo info,
            Transform parent,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation)
        {
            bool parentWasProvided = parent != null;
            AsyncAssetHandle<GameObject> loadHandle = Backend.LoadAssetAsync<GameObject>(info);
            bool canceled = false;

            HandleState instState = HandleState.Rent(
                releaseCallback: null,
                cancelCallback: () =>
                {
                    canceled = true;
                    loadHandle.Cancel();
                    loadHandle.Release();
                },
                progressCallback: () => loadHandle.Progress,
                returnToPool: false);

            int instGen = instState.Generation;
            CompleteInstantiateAsync(
                info,
                loadHandle,
                instState,
                instGen,
                () => canceled,
                parent,
                parentWasProvided,
                worldPositionStays,
                hasPose,
                position,
                rotation).Forget();

            return new AsyncInstantiateHandle(instState, instGen);
        }

        private static async UniTaskVoid CompleteInstantiateAsync(
            VFSAssetInfo info,
            AsyncAssetHandle<GameObject> loadHandle,
            HandleState instState,
            int instGen,
            Func<bool> isCanceled,
            Transform parent,
            bool parentWasProvided,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation)
        {
            try
            {
                await loadHandle;

                if (isCanceled() || !instState.IsValid(instGen))
                {
                    loadHandle.Release();
                    return;
                }

                if (!loadHandle.IsSucceed || loadHandle.Asset == null)
                {
                    string err = loadHandle.Error ?? $"预制体加载失败: {info.VfsPath}";
                    loadHandle.Release();
                    instState.MarkFailed(err);
                    return;
                }

                if (parentWasProvided && parent == null)
                {
                    loadHandle.Release();
                    instState.MarkCanceled("异步实例化目标父节点已销毁。");
                    return;
                }

                GameObject instance = SpawnPrefabInstance(loadHandle.Asset, parent, worldPositionStays, hasPose, position, rotation);
                if (instance == null)
                {
                    loadHandle.Release();
                    instState.MarkFailed($"预制体实例化返回空对象: {info.VfsPath}");
                    return;
                }

                // 将 loadHandle 的引用租约完整转移给产出的 GameObject
                AttachInstanceReleaser(instance, info.Guid, loadHandle.state, loadHandle.generation);
                instState.MarkInstanceSucceeded(instance);
            }
            catch (Exception ex)
            {
                loadHandle.Release();
                if (instState.IsValid(instGen))
                    instState.MarkFailed(ex.Message);
            }
        }

        private static AsyncInstantiateHandle<T> InstantiateComponentAsyncCore<T>(
            VFSAssetInfo info,
            Transform parent,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation) where T : Component
        {
            bool parentWasProvided = parent != null;
            AsyncAssetHandle<GameObject> loadHandle = Backend.LoadAssetAsync<GameObject>(info);
            bool canceled = false;

            HandleState instState = HandleState.Rent(
                releaseCallback: null,
                cancelCallback: () =>
                {
                    canceled = true;
                    loadHandle.Cancel();
                    loadHandle.Release();
                },
                progressCallback: () => loadHandle.Progress,
                returnToPool: false);

            int instGen = instState.Generation;
            CompleteInstantiateComponentAsync<T>(
                info,
                loadHandle,
                instState,
                instGen,
                () => canceled,
                parent,
                parentWasProvided,
                worldPositionStays,
                hasPose,
                position,
                rotation).Forget();

            return new AsyncInstantiateHandle<T>(instState, instGen);
        }

        private static async UniTaskVoid CompleteInstantiateComponentAsync<T>(
            VFSAssetInfo info,
            AsyncAssetHandle<GameObject> loadHandle,
            HandleState instState,
            int instGen,
            Func<bool> isCanceled,
            Transform parent,
            bool parentWasProvided,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation) where T : Component
        {
            try
            {
                await loadHandle;

                if (isCanceled() || !instState.IsValid(instGen))
                {
                    loadHandle.Release();
                    return;
                }

                if (!loadHandle.IsSucceed || loadHandle.Asset == null)
                {
                    string err = loadHandle.Error ?? $"预制体加载失败: {info.VfsPath}";
                    loadHandle.Release();
                    instState.MarkFailed(err);
                    return;
                }

                if (loadHandle.Asset.GetComponent<T>() == null)
                {
                    loadHandle.Release();
                    instState.MarkFailed($"预制体 '{info.VfsPath}' 根节点未挂载组件 {typeof(T).Name}。");
                    return;
                }

                if (parentWasProvided && parent == null)
                {
                    loadHandle.Release();
                    instState.MarkCanceled("异步实例化目标父节点已销毁。");
                    return;
                }

                GameObject instance = SpawnPrefabInstance(loadHandle.Asset, parent, worldPositionStays, hasPose, position, rotation);
                if (instance == null)
                {
                    loadHandle.Release();
                    instState.MarkFailed($"预制体实例化返回空对象: {info.VfsPath}");
                    return;
                }

                T component = instance.GetComponent<T>();
                if (component == null)
                {
                    loadHandle.Release();
                    if (Application.isPlaying)
                        UnityEngine.Object.Destroy(instance);
                    else
                        UnityEngine.Object.DestroyImmediate(instance);
                    instState.MarkFailed($"预制体 '{info.VfsPath}' 实例化后未找到组件 {typeof(T).Name}。");
                    return;
                }

                // 将 loadHandle 的引用租约完整转移给产出的根 GameObject
                AttachInstanceReleaser(instance, info.Guid, loadHandle.state, loadHandle.generation);
                instState.MarkInstanceSucceeded(instance, component);
            }
            catch (Exception ex)
            {
                loadHandle.Release();
                if (instState.IsValid(instGen))
                    instState.MarkFailed(ex.Message);
            }
        }

        private static GameObject SpawnPrefabInstance(
            GameObject prefab,
            Transform parent,
            bool worldPositionStays,
            bool hasPose,
            Vector3 position,
            Quaternion rotation)
        {
            if (hasPose)
                return UnityEngine.Object.Instantiate(prefab, position, rotation, parent);
            if (parent != null)
                return UnityEngine.Object.Instantiate(prefab, parent, worldPositionStays);
            return UnityEngine.Object.Instantiate(prefab);
        }

        private static void AttachInstanceReleaser(GameObject instance, string guid, HandleState state, int generation)
        {
            VFSInstanceReleaser releaser = instance.GetComponent<VFSInstanceReleaser>();
            if (releaser == null)
                releaser = instance.AddComponent<VFSInstanceReleaser>();
            releaser.Initialize(guid, state, generation);
            VFSDiagnosticsTracker.UpgradeHandleToInstance(state, generation, instance, VFSHandleOperationKind.Instantiate, guid);
        }

        private static bool TryNormalizeAssetType(Type assetType, out Type resolvedType, out string error)
        {
            if (assetType == null)
            {
                resolvedType = typeof(UnityEngine.Object);
                error = null;
                return true;
            }

            if (!typeof(UnityEngine.Object).IsAssignableFrom(assetType))
            {
                resolvedType = null;
                error = $"资产目标类型必须继承自 UnityEngine.Object（当前传入: {assetType.FullName}）。";
                return false;
            }

            resolvedType = assetType;
            error = null;
            return true;
        }

        private static bool TryResolveByPath(string vfsPath, out VFSAssetInfo info, out string error) =>
            TryResolveByPath(vfsPath, rawFile: false, out info, out error);

        private static bool TryResolveByPath(string vfsPath, bool rawFile, out VFSAssetInfo info, out string error)
        {
            if (activeBackend == null)
            {
                info = null;
                error = "VirtualFileSystem 尚未初始化，请先调用 InitAsync。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(vfsPath))
            {
                info = null;
                error = "VFS 路径不能为空。";
                return false;
            }
            if (!activeBackend.TryResolveAssetByPath(vfsPath, rawFile, out info))
            {
                error = rawFile
                    ? $"未找到 VFS 路径对应的 RawFile 资源: '{vfsPath}'"
                    : $"未找到 VFS 路径对应的资源: '{vfsPath}'";
                return false;
            }
            error = null;
            return true;
        }

        private static bool TryResolveAllByPath(string vfsPath, List<VFSAssetInfo> output, out string error)
        {
            if (activeBackend == null)
            {
                error = "VirtualFileSystem 尚未初始化，请先调用 InitAsync。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(vfsPath))
            {
                error = "VFS 路径不能为空。";
                return false;
            }
            if (!activeBackend.TryResolveAllAssetsByPath(vfsPath, output))
            {
                error = $"未找到 VFS 路径对应的资源: '{vfsPath}'";
                return false;
            }
            error = null;
            return true;
        }

        private static bool TryResolveByRef<T>(VFSAssetReference<T> reference, out VFSAssetInfo info, out string error) where T : UnityEngine.Object =>
            TryResolveByGuid(reference?.Guid, rawFile: false, out info, out error);

        private static bool TryResolveByRef(VFSAssetReference reference, out VFSAssetInfo info, out string error) =>
            TryResolveByGuid(reference?.Guid, rawFile: reference is VFSRawReference, out info, out error);

        private static bool TryResolveByRef(VFSSceneReference reference, out VFSAssetInfo info, out string error) =>
            TryResolveByGuid(reference?.Guid, rawFile: false, out info, out error);

        private static bool TryResolveByRef(VFSRawReference reference, out VFSAssetInfo info, out string error) =>
            TryResolveByGuid(reference?.Guid, rawFile: true, out info, out error);

        private static bool TryResolveForDownload(VFSAssetReference reference, out VFSAssetInfo info, out string error)
        {
            if (activeBackend == null)
            {
                info = null;
                error = "VirtualFileSystem 尚未初始化，请先调用 InitAsync。";
                return false;
            }
            if (reference == null || !reference.IsValid)
            {
                info = null;
                error = "VFSAssetReference 为空（未绑定 GUID）。";
                return false;
            }

            if (reference is VFSRawReference)
            {
                if (activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: true, out info))
                {
                    error = null;
                    return true;
                }
                error = $"未找到 GUID 对应的 VFS RawFile 资源: '{reference.Guid}'";
                return false;
            }

            if (reference is VFSSceneReference)
            {
                if (activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out info) &&
                    info.Kind == VFSAssetKind.Scene)
                {
                    error = null;
                    return true;
                }
                info = null;
                error = $"未找到 GUID 对应的 VFS 场景资源: '{reference.Guid}'";
                return false;
            }

            if (activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: false, out info))
            {
                error = null;
                return true;
            }

            if (reference.GetType() == typeof(VFSAssetReference) &&
                activeBackend.TryResolveAssetByGuid(reference.Guid, rawFile: true, out info))
            {
                error = null;
                return true;
            }

            error = $"未找到 GUID 对应的 VFS 资源: '{reference.Guid}'";
            return false;
        }

        private static bool TryResolveByGuid(string guid, bool rawFile, out VFSAssetInfo info, out string error)
        {
            if (activeBackend == null)
            {
                info = null;
                error = "VirtualFileSystem 尚未初始化，请先调用 InitAsync。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(guid))
            {
                info = null;
                error = "VFSAssetReference 为空（未绑定 GUID）。";
                return false;
            }
            if (!activeBackend.TryResolveAssetByGuid(guid, rawFile, out info))
            {
                error = rawFile
                    ? $"未找到 GUID 对应的 VFS RawFile 资源: '{guid}'"
                    : $"未找到 GUID 对应的 VFS 资源: '{guid}'";
                return false;
            }
            error = null;
            return true;
        }

        private static AssetHandle FailedAssetSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AssetHandle(state, state.Generation);
        }

        private static AssetHandle<T> FailedAssetSync<T>(string error) where T : UnityEngine.Object
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AssetHandle<T>(state, state.Generation);
        }

        private static AsyncAssetHandle FailedAssetAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AsyncAssetHandle(state, state.Generation);
        }

        private static AsyncAssetHandle<T> FailedAssetAsync<T>(string error) where T : UnityEngine.Object
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AsyncAssetHandle<T>(state, state.Generation);
        }

        private static SubAssetsHandle<T> FailedSubAssetsSync<T>(string error) where T : UnityEngine.Object
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new SubAssetsHandle<T>(state, state.Generation);
        }

        private static AsyncSubAssetsHandle<T> FailedSubAssetsAsync<T>(string error) where T : UnityEngine.Object
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AsyncSubAssetsHandle<T>(state, state.Generation);
        }

        private static RawAssetHandle FailedRawSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new RawAssetHandle(state, state.Generation);
        }

        private static AsyncRawAssetHandle FailedRawAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error);
            return new AsyncRawAssetHandle(state, state.Generation);
        }

        private static AsyncInstantiateHandle FailedInstantiateAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new AsyncInstantiateHandle(state, state.Generation);
        }

        private static AsyncInstantiateHandle<T> FailedInstantiateAsync<T>(string error) where T : Component
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new AsyncInstantiateHandle<T>(state, state.Generation);
        }

        private static SceneHandle FailedSceneSync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new SceneHandle(state, state.Generation);
        }

        private static AsyncSceneHandle FailedSceneAsync(string error)
        {
            HandleState state = HandleState.CreateImmediateFailure(error, returnToPool: false);
            return new AsyncSceneHandle(state, state.Generation);
        }
    }
}
