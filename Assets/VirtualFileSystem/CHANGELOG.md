# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.5.1] - 2027-01-01

### Added
- **运行时 `System.Type` 非泛型加载重载**：`VirtualFileSystem` 新增 `LoadAsset(string, Type)` / `LoadAssetAsync(string, Type)`、`LoadAsset(VFSAssetReference, Type)` / `LoadAssetAsync(VFSAssetReference, Type)` 与 `LoadSubAsset(string, string, Type)` / `LoadSubAssetAsync(string, string, Type)`，满足配置表或反射动态传入目标类型的加载场景（`null` 默认按 `UnityEngine.Object` 加载，非 `UnityEngine.Object` 类型统一静默返回 `Failed` 句柄）。
- **目录前缀级本地就绪查询**：`VirtualFileSystem` 新增 `IsLocallyReadyByPrefix(string vfsFolderPrefix, bool recursive = true)`，按包名去重校验指定虚拟目录/磁盘前缀下全部资产及依赖包是否已在本地就绪（未匹配到任何资产时返回 `false` 防拼写误判）。
- **场景弱引用 `LoadSceneParameters` 同步重载**：补齐 `VirtualFileSystem.LoadScene(VFSSceneReference, LoadSceneParameters)` 与 `sceneRef.LoadScene(LoadSceneParameters)` 扩展方法。
- **业务层 API 速查手册与回归覆盖**：新增标准 UPM 文档 `Assets/VirtualFileSystem/Documentation~/API_Reference.md`（按 11 组场景速查全部公开 API 与句柄能力，并在 `README.md` 提供直达入口）；新增 PlayMode 回归用例 `TypeOverloads_PrefixReadiness_AndSceneParametersRef_WorkOnRealBundleBackend` 并扩充 `Tools/Test-VFSSource.ps1` Editor + Player 双端 12/12 API 契约校验。

## [1.5.0] - 2027-01-01

### Added
- **运行时四维全景状态快照（`VFSRuntimeSnapshot`）**：
  - **内存态增强**：`VFSPackageSnapshot` 新增包来源（`BuildIn` / `Persistent` / `Editor`）、零引用空闲时长与距自动卸载剩余时间，以及**反向持有链 `HeldBy`**（`Resident` / `Asset:<path> (Ref:N)` / `Scene:<path>`）；仅统计精确 `.pkg` 体积与计数，保障 Editor / Dev / Release 三端口径一致。
  - **轻量 Basic 句柄追踪与泄漏基线 Diff**：新增内部 `VFSDiagnosticsTracker` 与 `VFSHandleSnapshot`（记录操作类型、同步/异步、目标类型、存活时长、托管实例 `GameObject` 名称/激活态及 `IsNewSinceBaseline` 标记，不采集 `StackTrace` 极致控开销）；`VFSRuntimeMonitor` 新增 `MarkBaseline()`、`ClearBaseline()`、`ClearEvents()` 与 `HasBaseline`，同时兼容真实 AB 后端与 Editor 模拟后端。
  - **后台异步磁盘覆盖率统计**：`IFileStorage` / `WindowsFileStorage` 新增 `ComputeDiskCoverageAsync`，公开 `VirtualFileSystem.RefreshDiskCoverageAsync()`；在后台线程池单飞去重计算清单包本地分布（随包 / 持久化 / 缺失）与持久化空间拆解（总占用 / 活跃清单包 / 可清理旧缓存与 `.download` 断点），彻底消除原 Monitor 主线程扫盘卡顿。
  - **在途下载快照与运行健康流水**：`VFSDownloadManager` 输出活跃批次与在途单包明细（含 Range 206 / Stream 200 模式与共享消费者数，并覆盖 `WeakOnline` 启动更新期）；新增固定容量环形缓冲 `VFSDiagnosticEvent` 记录初始化、加载失败、坏包回退、误克隆自愈与回收事件。
- **深色现代 DevTools 风格游戏内监控面板（`VFSRuntimeMonitor`）**：
  - 纯代码 9-slice 圆角自绘纹理与深灰蓝配色（零外部资源依赖，关闭或销毁时统一释放纹理保持关闭态绝对零开销）；
  - 折叠态为顶部紧凑深色状态胶囊（精确测宽、支持实时下载速率与错误红点提示）；展开态提供等宽三联 KPI 概览卡（内存 / 磁盘分段进度条 / 下载）与 5 个功能页签（`Packages` 双向展开与空闲倒计时、`Handles & Assets` 基线 Diff 筛选、`Disk` 分布与可清理拆解、`Downloads` 批次与单包进度条、`Scenes & Log` 活跃场景与分级流水），内置 200 行大表分页与窗口自由拖动缩放。
- **自动化回归测试与契约覆盖**：新增 `VFSObservabilityPlayModeTests`（5 条 PlayMode 用例，覆盖关闭零追踪、启动前置捕获、基线 Diff、并发单飞磁盘覆盖率与可清理空间统计、在途共享下载快照及失败句柄零泄漏），并同步扩充 `Tools/Test-VFSSource.ps1` Editor + Player 双端 10/10 API 契约校验。

### Changed
- **Monitor 启动前置联动**：`VirtualFileSystem` 初始化时若配置 `<EnableRuntimeMonitor>true</EnableRuntimeMonitor>`（或调用方提前开启 Monitor），将在 `pending.InitializeAsync(...)` 执行前即激活追踪与流水记录，确保启动阶段热更、回退与常驻包加载从第 0 帧完整可见；关闭 Monitor 或 `Shutdown()` 时即刻清空追踪表与流水缓冲。

## [1.4.0] - 2026-12-29

### Added
- **强类型组件托管实例化 API**：`VirtualFileSystem` 新增 `Instantiate<T>` 与 `InstantiateAsync<T>`（同步/异步全套路径与 `VFSAssetReference<T>` 重载，`where T : Component`）、强类型异步句柄 `AsyncInstantiateHandle<T>`（同时提供 `Instance` 组件与 `GameObject` 属性）以及 `ReleaseInstance(Component)`；实例化前自动预检预制体根节点是否挂载目标组件，避免产出孤儿物体或引用泄漏。
- **弱引用对称重载与便捷扩展方法**：
  - `VirtualFileSystem` 补齐 `LoadAllSubAssets<T>(VFSAssetReference)`、`LoadAllSubAssetsAsync<T>(VFSAssetReference)`、`CreateDownload(VFSAssetReference)` 与 `CreateDownload(IEnumerable<VFSAssetReference>)` 重载；
  - 新增 `VFSAssetReferenceExtensions`，按引用种类精准暴露 `LoadAsset`/`LoadAssetAsync`、`LoadAllSubAssets`/`LoadAllSubAssetsAsync`、`Instantiate`/`InstantiateAsync`、`LoadScene`/`LoadSceneAsync`、`LoadRawFile`/`LoadRawFileAsync`、`Contains`、`IsLocallyReady` 与 `CreateDownload`（天然 `null` 安全，IDE 自动补全仅展示对应引用类型合法的操作）。
- **自动化回归测试覆盖**：在 `VFSRuntimeLoadingPlayModeTests` 新增 4 条真实 AB 后端 PlayMode 回归用例，并在 `Tools/Test-VFSSource.ps1` 补齐新公开 API 的 Editor + Player 编译期契约校验。

### Changed
- **分包与分析预估体积改按当前平台导入产物计算**：`DependencyGraphBuilder` 对经 Importer 转码的资产（贴图、模型、音频、Shader、视频等）改为通过 `AssetDatabaseExperimental` 优先读取当前激活构建平台在 `Library/Artifacts/` 下的导入产物总大小（缺失时自动回退源文件大小）；`RawFile` 与 `.unity`/`.prefab`/`.mat`/`.asset` 等 Unity 原生序列化资产继续取 `Assets/` 文件大小；分析面板列头、KPI 与提示统一更新为「预估体积」，`README.md` 补充试算与构建前切换目标构建平台的使用约定。

### Fixed
- **修复真实 AB 后端按 `Component` 类型加载 Prefab 必失败的双后端不一致问题**：`VFSResourceManager` 同步与异步单资产加载当目标类型为 `Component` 时，改为从 `AssetBundle` 加载 `GameObject` 后取根组件，与 Editor 模拟后端及 `VFSAssetReference<TComponent>` 行为完全对齐。
- **修复异步加载失败未手动 `Release()` 时的引用计数与依赖包泄漏**：`VFSResourceManager` 改为在主包资产载荷加载成功后再将依赖包移交至 `HeldPackages`，并在消费者失败/取消终态时自动幂等归还 `RefCount`，确保失败句柄不占用任何引用计数。
- **消除 `SubAssetsHandle<T>.Assets` / `AsyncSubAssetsHandle<T>.Assets` 重复访问分配 GC**：`VFSResourceManager` 与 `EditorAssetDatabaseBackend` 过滤子资产时均直接构造真实类型 `T[]`，使 `handle.Assets` 连续读取零分配命中。
- **修复依赖分析筛选下拉框出现多余二级子菜单**：替换 `VFSAnalysisPanel` 分类下拉项标签中的 `/` 字符为 `+`（`Explicit + Merge`、`常驻 + 环路`），避免 Unity `EditorGUILayout.Popup` 将 `/` 误解析为子菜单分隔符。

## [1.3.1] - 2026-12-28

### Added
- **Inspector 弱引用与 VFS 目录树双联动 Ping 定位**：点击 `VFSAssetReference` / `VFSSceneReference` / `VFSRawReference` 字段时，在继续 `EditorGUIUtility.PingObject` 定位 Project 原资产的同时，联动通知已打开的 `VFSBrowser` 窗口自动展开祖先目录（含 Multiple Sprite 等子资产行）、滚动定位并播放黄色圆角胶囊高亮淡出效果（不抢占 Inspector 焦点，未打开 `VFSBrowser` 时不强行弹窗；同 GUID 多挂载点支持全部高亮并在连续点击时循环切换）。
- **弱引用绘制器视觉与数组展示优化**：在 `VFSAssetReferenceDrawer` 右侧 Picker 圆点处叠加淡绿色半透明底色与细分隔线，直观区分弱引用与原生强引用字段；当弱引用作为数组/`List` 直接元素时自动省略无意义的 32 位 GUID 左侧标签并让框体铺满整行。
- **`VFSBrowser` 零磁盘空态引导**：目录树无任何虚拟磁盘时在视图中央绘制引导提示（支持左上角 `+` 或右键快速新建磁盘）。

### Changed
- **取消内置 `Default` 虚拟磁盘，改由弱引用弹窗选盘加入**：移除强制置顶且不可改名/删除的内置 `Default` 磁盘设计（原有 `Default.xml` 自动降级为普通磁盘可自由管理）；`VFSDiskStore` 提供 `GetDisks` / `WillUpgradeExistingAssetInDisk` / `AddAssetToDisk`；弱引用「尚未加入 VFS / 尚未以 Raw 加入 VFS」按钮改为下拉选择当前已有磁盘插入，若目标磁盘子树中已存在同 GUID 节点则自动就地升级为 `AssetAndRaw`（0 磁盘时提供快捷入口打开 `VFSBrowser`）。
- **收拢顶部菜单入口**：移除 `VFS/构建与分析` 与 `VFS/启动配置` 两项顶菜单，导出包仅保留 `VFS/虚拟文件系统` 唯一顶菜单入口；在 `VFSBrowser` 顶部工具栏后端切换按钮右侧新增构建与分析入口按钮（图标优先使用 `overlays/toolstoggle`），点击直达 `VFSAnalysisWindow` 并在窗口 Tab 栏人工切换「构建与部署 / 依赖与分包分析 / 启动配置」。
- **`Standalone` 模式允许预填并保留远端冗余参数**：`VFSBootConfigPanel` 在 `PlayMode == Standalone` 时不再禁用远端根地址、追加平台/版本开关与并发下载数输入框，支持提前预填并随 `vfs_config.xml` 保存（预填合法 URL 时实时展示预览，运行期 `Standalone` 仍保持 100% 离线零网络行为），便于现场仅改 `PlayMode` 即可切为联网热更而无需重填地址；补充 `Standalone_PreservesRedundantRemoteFieldsInXml_AndDoesNotCreateRemoteSource` 单元测试。

## [1.3.0] - 2026-12-28

### Added
- **超大场景独占纯叶子二次拆分**：在 `VFSBundleGrouper` 中新增针对大型独立美术场景的独占纯叶子自动拆分策略（`SplitLargeSceneExclusiveLeaves`），解决纯美术场景因内联海量独占贴图/模型导致微调 `.unity` 需重打、重下整包的痛点，且数学上保证零冗余、零造环、卸载生命周期 100% 随所属场景：
  - **门禁触发**：仅当 `SceneBundle` 的独占内联源体积 `≥ 64 MB` 时触发，中小型场景保持 `1 场景 = 1 包`；
  - **单轮快照纯叶子剥离**：仅剥离直接依赖为空或仅指向已分配共享包/常驻 Shader 包的纯叶子独占资产，Prefab / 材质 / 动画等非叶子资产继续留在场景主包内；
  - **三档粒度分流**：单文件 `≥ 16 MB` 按资产 GUID 独立成包（`scene_excl_large_<assetGuid>`）；其余中小纯叶子按 `MD5(sceneGuid)` 隔离作用域后按物理目录聚包（`scene_excl_<sceneHash>_dir_<dirHash>`），其中 `< 2 MB` 碎目录保留场景内联防碎包，`≥ 128 MB` 超重扁平目录自动按 GUID FNV-1a 哈希拆入固定 8 个确定性子桶（`scene_excl_<sceneHash>_dir_<dirHash>_00..07`），增删资源零跳桶；
  - **脚本级参数配置与日志**：`VFSGroupingOptions` 新增 5 个默认阈值属性（支持通过 `VFSBuildPipeline.SetGroupingOptions` 调整，设 `SceneExclusiveSplitThresholdBytes = 0` 可关闭），`VFSGroupingResult` 与 `VFSBuildPipeline` 构建日志同步输出场景拆包统计。
- **分析面板场景独占拆包展示与 `.asset` 主资产类型精准归类**：`VFSAnalysisPanel` 新增 `场景独占拆包` 分类筛选、分类统计行（`SceneExcl`）、KPI 拆包统计与 `SceneLarge` / `SceneDir` / `SceneBucket` 标签（4 色体积分布归入 `场景` 分段）；对 `.asset` 后缀文件新增按主资产类型缓存识别，避免序列化 `Texture2D` / `Cubemap` / `Mesh` 资产被误归入「其他」。
- **自动化测试覆盖**：在 `VFSBundleGrouperTests` 中新增 4 条场景独占拆包边界、零跳桶、双场景同目录零碰撞及关闭开关回归测试，并同步补齐 `VFSManifestAndPathTests` 默认参数断言。

## [1.2.1] - 2026-12-28

### Added
- **依赖与分包分析面板详情检视器增强（`VFSAnalysisPanel`）**：
  - 「包含资产（含内联）」页签新增排序切换（默认 `体积 ↓`，支持 `体积 ↓` / `体积 ↑` / `路径 A-Z` / `类型+体积 ↓`），并新增按总体积降序排列的资产类型构成筛选条（涵盖 `贴图` / `模型` / `材质` / `预制体` / `动画` / `音频` / `场景` / `Shader` / `视频` / `其他`，支持点击单类型筛选、悬停查看主/内联占比明细及窄窗 `+N ▾` 折叠），分组头同步显示筛选后数量与总源体积，资产行补齐类型标签；
  - 「直接依赖 / 被谁依赖」页签新增排序切换（默认 `体积 ↓`，支持 `体积 ↓` / `体积 ↑` / `名称 A-Z` / `分组+体积 ↓`）；
  - 详情面板引入缓存排序（`DetailViewCache`）与滚动视口裁剪虚拟绘制，大幅提升数千级内联资产大包的浏览流畅度。

### Fixed
- **修复 VFS 目录树删除或变更后 Inspector 弱引用未及时提示未入库的问题**：
  - `VFSDiskStore.LoadAll()` 重建目录树后自动同步通知所有已打开的 `VFSBrowser` 切换到新 `Root`，`VFSTreeView` 暴露 `ModelRoot` 供 `VFSBrowser` 显式保存，且 `VFSDiskStore.SaveAll()` 同步更新 `cachedRoot`，根治外部重载后树引用分裂导致删除未落盘与索引未更新的问题；
  - `VFSDiskStore` 与 `VFSAssetSyncPostprocessor` 在目录树变更或同步完成后统一调用 `InternalEditorUtility.RepaintAllViews()`，确保 Inspector 中所有 `VFSAssetReferenceDrawer` 实时重绘并展开/收起「尚未加入 VFS / 尚未以 Raw 加入 VFS」提示条；
  - 新增 EditMode 回归用例 `DiskStore_LoadAll_SynchronizesOpenVfsBrowserRoot`。

## [1.2.0] - 2026-12-21

### Added
- **配置化启动与严格 XML 配置解析**：新增 `VFSBootConfig` 与全平台异步加载器 `VFSBootConfigLoader`（桌面/iOS/Editor 直读，Android/WebGL 通过 `UnityWebRequest` 读取），配置路径 `VFSPaths.BootConfigFilePath` 固定位于 `StreamingAssets/Nova/vfs_config.xml`（与平台随包资源目录平级隔离）；配置划分为 `<Boot>`（`PlayMode`、`RemoteBaseUrl`、`AppendPlatformAndAppVersion`、`AutoLoadResidentShaders`、`WarmUpShaderVariants`、`MaxConcurrentDownloads`）与 `<Runtime>`（`LogLoadErrors`、`IdleUnloadDelaySeconds`、`EnableRuntimeMonitor`）两区，并对缺失文件、XML 语法错误、未知/重复节点、非法或数字枚举、联网空地址或非法 URL 实行 Fail-Loud 严格校验（兼容 UTF-8 BOM）。
- **编辑器「启动配置」可视化面板与 CI 辅助工具**：在 `VFSAnalysisWindow`（「VFS/构建与分析」）新增「启动配置」页签及快捷菜单 `VFS/启动配置`，支持可视化编辑 `<Boot>` 启动参数、实时校验与最终远端 URL 预览、脏标记显式保存、重新读取、定位/打开配置文件与一键重置为默认离线配置（保存时 `<Runtime>` 固定按代码默认值输出）；新增 `VFSBootConfigEditorUtility.EnsureDefaultBootConfigExists()` 供编辑器与 CI 脚本调用。
- **运行期动态参数接口与测试覆盖**：新增可读写属性 `VirtualFileSystem.IdleUnloadDelaySeconds`（`SetIdleUnloadDelay` 同步补齐 `NaN` / `Infinity` 与负数的安全钳制），以及 `VFSRuntimeMonitor.SetEnabled(bool)` 与 `VFSRuntimeMonitor.IsExpanded` 状态属性；补齐 `VFSBootConfigTests`（EditMode）、`VFSBootConfigAndIdempotentPlayModeTests`（PlayMode）回归测试套件与公开 API 契约校验。

### Changed
- **收敛为唯一配置化无参启动入口（Breaking）**：`VirtualFileSystem.InitAsync` 公开签名收敛为 `InitAsync(Func<VFSDownloadHandle, UniTask> onWeakOnlineUpdateAsync = null, CancellationToken ct = default)`，移除带 `VFSPlayMode` / `IRemoteFileSource` 参数的公开重载，并将 `VFSInitOptions` 及 `InitAsync(VFSInitOptions, ...)` 降级为 `internal`；真实后端（Player 与 Editor 真实 AB 模式）启动时自动加载并校验 `StreamingAssets/Nova/vfs_config.xml`，Editor `AssetDatabase` 模拟后端不依赖该配置文件以保持零打包开发体验。
- **重复初始化幂等与并发重入防护**：`VirtualFileSystem` 已完成初始化后再次调用 `InitAsync` 时改为打印 `Debug.LogWarning` 并安全忽略返回；若前一次初始化尚未完成即发生并发重入，则直接抛出 `InvalidOperationException`；初始化异常或 `Shutdown()` 时统一复位 `logLoadErrors` 与 `idleUnloadDelaySeconds`。
- **运行时监控面板改用顶部悬浮标题条交互（Breaking）**：`VFSRuntimeMonitor` 不再依赖旧 `UnityEngine.Input` 快捷键系统（移除 `ToggleKey`、`SetToggleKey` 及原 `VFSInitOptions.MonitorToggleKey`）；启用后在屏幕顶部显示可点击的 `Nova VFS Monitor` 悬浮标题条，点击展开完整监控窗口，`Hide()` 折叠回标题条，`SetEnabled(false)` 彻底关闭并销毁组件以维持关闭态零 `OnGUI` 开销。

## [1.1.2] - 2026-12-20

### Fixed
- **修复 `Shutdown()` 期间在途 `AsyncSceneHandle` 永久挂起**：`VFSSceneLoader.Shutdown()` 与 `EditorAssetDatabaseBackend.Shutdown()` 现会主动将所有在途场景句柄标记为 `Canceled`，避免 `await handle` 永久阻塞。
- **修复跨 `AppVersion` 升级后旧缓存滞留**：`WindowsFileStorage.CleanUnusedPersistentFiles` 仅在离线 `version.txt` 对应清单与当前 `activeManifest.AppVersion` 匹配时保留该离线版本，跨大版本失效的旧清单、旧包及悬空 `version.txt` 可由 `ClearUnusedCacheAsync()` 正常回收。
- **补齐在途下载缓存清理保护**：`RuntimeBundleBackend.ClearUnusedCacheAsync()` / `ClearAllCacheAsync()` 将 `VFSDownloadManager` 的在途下载包纳入保护集合，避免清理 `Downloads/` 时误删正在写入的 `.download` 临时文件。
- **修复 `VFSDownloadManager` 同步失败/并发结束路径的 CTS 释放竞态、临时路径异常挂起与秒恢复竞态**：`GetTempDownloadPath` 纳入 `try` 块防止目录创建失败导致等待者永久挂起；完成态先置 `IsCompleted = true`、按任务实例引用移除 `inFlight` 并释放 `SharedCts` 后再通知 `Gate`，杜绝同步回调立即重试同包时误删新任务；为正在取消退出的任务增加 `IsCanceling` 等待机制，防止 `Pause()` 后瞬间 `Resume()` 误加入即将取消的旧任务。
- **强化 `WeakOnline` 坏包无法移除与指针替换失败时的 Fail-Closed 保护**：校验发现损坏持久化包但无法删除时立刻中止更新并回退旧版；提交 `version.txt` 前对全清单执行 `IsLocalPackageVerifiedFast` 门禁；`WindowsFileStorage.ReplaceFile` 移除末次重试“先删旧目标再移动”的破坏性降级，确保替换失败时完整保留旧 `version.txt`；`OnWeakOnlineUpdateAsync` 回调绑定初始化 `CancellationToken`，外部 `Shutdown()` 可立刻唤醒暂停批次并复位初始化态。
- **修复暂停中的批量下载遇 `Shutdown()` 挂起、回调异常隔离与清理缓存并发门闩**：`VFSDownloadManager` 仅在首次 `Start()` 时登记活跃 `VFSDownloadHandle`（拦截 `Shutdown()` 后的延迟启动、避免未启动句柄累积），`Shutdown()` 时以 `try/catch` 隔离业务 `Completed` 回调异常并唤醒全部暂停批次；`ClearAllCacheAsync()` 增加清理门闩使新下载等待清理结束再建断点。
- **完善跨 `AppVersion` 同 `ResVersion` 清理**：大版本升级且新旧复用相同 `ResVersion` 时，`CleanUnusedPersistentFiles` 仍校验持久化清单的 `AppVersion`，自动回收旧大版本清单、包体与悬空 `version.txt`。
- **修复 `HandleState` 与 `VFSDownloadHandle` 完成通知顺序**：调整 `CompleteAndNotify()` 与 `Finish()` 先触发 `OnCompleted` / `Completed` 回调再唤醒 `await` 门闩，确保完成回调始终早于 `await` 恢复（不因 `using` 提前释放而丢失回调）。
- **消除跨目录同名场景加载歧义**：`VFSSceneLoader` 改为按完整 `UnityAssetPath` 调用 `SceneManager.LoadScene` / `LoadSceneAsync` 并按 `Scene.path` 精确匹配，与 `EditorAssetDatabaseBackend` 保持一致。

## [1.1.1] - 2026-12-20

### Fixed
- **`Online` 清理缓存保护离线指针版本**：`WindowsFileStorage.CleanUnusedPersistentFiles` 在清理前额外解析 `AssetFiles/version.txt`，将离线指针指向的清单目录与其引用的全部 `.pkg` 一并纳入保留集合及校验缓存修剪范围；若 `version.txt` 无效或对应离线清单不可读，采用 Fail-Closed 策略中止清理防止误删离线回退版本。

### Documentation
- 明确 `LoadSceneAsync` 在 `LoadSceneMode.Single` 进入 Unity 原生加载阶段后的 `Cancel()` 取消契约（解锁异步队列而非阻止场景激活），并补充挂起场景加载中途 `Shutdown()` 的 PlayMode 交错回归测试。

## [1.1.0] - 2026-12-20

### Added
- **空闲零引用自动卸载驱动**：配置 `VFSInitOptions.IdleUnloadDelaySeconds > 0` 时由框架内置轻量异步轮询自动回收零引用包（自适应间隔 `[0.1s, 5.0s]`，零回收项时零 GC）。
- **可配置分包参数缓存与显式平台路径**：新增 `VFSBuildPipeline.SetGroupingOptions` / `GetGroupingOptions` 静态参数缓存；`VFSEditorPaths` 统一按 `VFSPlatform`（由 `BuildTarget` 映射）解析各平台构建与缓存目录。
- **IL2CPP `link.xml` 自动同步**：SBP 构建完成后自动将生成的 `link.xml` 幂等同步至 `Assets/VFS/Generated/link.xml`。
- **原生误克隆自愈告警**：`VFSInstanceReleaser` 触发激活态原生 `Object.Instantiate` 自愈时默认输出 `Debug.LogWarning`。

### Changed
- **运行时资源管理模块化重构**：将 `VFSResourceManager` 拆分为 `VFSPackageStore`、`VFSSceneLoader` 与 `VFSResourceManager` 三个内部协作模块，收敛三套重复异步资产加载管线，实现并发消费者共享实时 `Progress` 与 `CancellationTokenSource` 唯一所有权自动释放。
- **跨机确定性构建**：二进制清单（v1）不再写入构建时间（时间与机器码仅保留于 UTF-8 `vfs_manifest_report.xml`），并对 Shader、依赖列表与破环遍历统一排序。
- **编辑器增量变更过滤**：`VFSAssetSyncPostprocessor` 通过 `VFSDiskStore.IsAnyAssetPathRelevant` 过滤无关资产改动，避免大工程全量重扫 `ReferenceFolder`。
- **弱引用相等性完善**：`VFSAssetReference.Equals` / `GetHashCode` 纳入引用种类（`Asset` / `Scene` / `RawFile`），避免同 GUID 混合集合碰撞。

### Fixed
- **三模式版本指针隔离**：`Online` 模式仅缓存 `Manifest/<remoteVersion>/` 而不覆写离线 `version.txt`，保障断网回退不丢失持久化完整旧版。
- **WeakOnline 提交前完整性保障**：升级 `verified_packages.txt` 记录 `FileName|Size|LastWriteTimeUtcTicks` 并改为原子批量落盘；`WeakOnline` 提交前自动校验未认证或时间戳变动的持久化包，拦截同长度损坏包并触发修复；同步加载持久化坏包时对齐回退随包副本。
- **SCC 原子破环与终态 DAG 门禁**：Bundle 级破环将 Tarjan 强连通分量锁定为不可拆分单元，破环结束后强制验证终态无环。
- **Fail-Closed 孤儿包清理**：删除历史版本时若任一留存清单缺失或不可读，中止物理删包以防误删。
- **多依赖加载防卸载与并发状态守卫**：异步多依赖加载中途立即临时钉住已加载包防止被 `UnloadUnusedAsync` 提前卸载；并发同步与异步加载增加状态守卫防迟到取消/失败覆写已就绪状态。
- **`Single` 场景挂起取消防队列卡死**：`LoadSceneAsync(LoadSceneMode.Single, allowSceneActivation: false)` 取消时自动放行激活并补齐 `isShutdown` 检查。
- **HTTP 非 Range 200 防大包 OOM 与下载稳定性**：Range 探测改用带字节上限的 `BoundedRangeDownloadHandler` 及时中止大包 `200` 响应并降级流式写盘；`VFSDownloadHandle.SpeedBytesPerSecond` 扣除暂停时长并在完成后冻结；并发 Worker 失败时等待全部 Worker 退出后再释放 `cancelCts`。

## [1.0.0] - 2026-12-20

### Added
- **虚拟目录树与弱引用系统**：提供 `VFSBrowser` 编辑器目录树（多磁盘分 XML 持久化、物理引用目录自动同步、子资产只读展开、单文件三态 `RawMode`、`MergeBundle` 合并打包、首包强引用审计），以及强类型弱引用 `VFSAssetReference<T>` / `VFSSceneReference` / `VFSRawReference` 与专属选择器。
- **自动依赖分包与 SBP 构建管线**：基于 `com.unity.scriptablebuildpipeline` 实现零配置自动分包（`2MB` 共享大包独立 / `512KB` 纯叶子 8 桶哈希 / Tarjan 资产真环合并 / Bundle 级 DAG 自动破环 / 内置与自定义 Shader 及 MonoScript 常驻分离），并配套 `VFSAnalysisWindow` 独立「构建与分析」窗口（支持试算分析、4 色堆叠体积分布、多列排序包表与上下游依赖链跳转）。
- **业务自主版本控制与全链路同构目录**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用统一结构（`version.txt + Manifest/<ResVersion>/ + Packages/*.pkg`），支持跨全应用版本历史管理、全量/差量文件夹与 `.zip` 导出、随包状态实时监控、删除版本自动回收孤儿 `.pkg`，以及手动修改 `version.txt` 秒级前进/回退。
- **现代异步运行时 API 与三模式热更**：基于 `UniTask` 实现同步/异步句柄彻底分离、`LoadAsset`/`LoadSubAsset`/`LoadAllSubAssets`、预制体手动与托管双路径（含激活态误克隆自愈）、统一 `RawAssetHandle`、原生习惯 `AllowSceneActivation` 场景加载与 `sceneUnloaded` 自动回收；支持 `Standalone` / `WeakOnline` / `Online` 三模式运行时切换、HTTP 206 Range 断点续传与 HTTP 200 流式自动降级、策略 X 跨上游共享包消费者计数，以及防杀毒软件短暂锁文件重试与 `version.txt` 防 CDN 缓存。
- **游戏内零常驻开销监控面板**：提供纯 Runtime IMGUI 的 `VFSRuntimeMonitor`（默认 `F9` 唤起，隐藏态零 `OnGUI` 开销），实时查看活跃包、引用计数、场景与持久化缓存占用。
