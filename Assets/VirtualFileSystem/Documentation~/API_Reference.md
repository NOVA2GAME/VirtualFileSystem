# Nova VirtualFileSystem 业务层 API 速查手册

> **命名空间**：`using Nova.VFS;`（异步等待配合 `using Cysharp.Threading.Tasks;`）  
> **阅读定位**：本手册面向日常业务开发，仅列出业务层可直接调用的公开 API，无需关心底层 AssetBundle、依赖拓扑或打包细节。

<p>
  <a href="#1-生命周期与全局状态">1. 生命周期</a> ·
  <a href="#2-查询与目录枚举">2. 查询枚举</a> ·
  <a href="#3-普通资产与子资产加载">3. 资产加载</a> ·
  <a href="#4-预制体托管实例化与销毁">4. 预制体实例化</a> ·
  <a href="#5-raw-原始文件加载">5. Raw 文件</a> ·
  <a href="#6-场景加载">6. 场景加载</a> ·
  <a href="#7-弱引用与便捷扩展方法">7. 弱引用扩展</a> ·
  <a href="#8-批量预下载与进度控制">8. 预下载</a> ·
  <a href="#9-内存回收磁盘缓存与工具">9. 内存与缓存</a> ·
  <a href="#10-运行时监控与诊断快照">10. 运行监控</a> ·
  <a href="#11-句柄公共能力速查">11. 句柄速查</a>
</p>

---

## 日常使用 5 条速记

1. **只管虚拟路径或拖拽弱引用**：静态配置优先在 Inspector 用 `VFSAssetReference<T>` / `VFSSceneReference` / `VFSRawReference`（零硬引用），动态拼路径用 `{DiskName}/{SubFolder}/{AssetName}`（无扩展名、不区分大小写）。
2. **手动句柄配 `using` 或 `Release()`**：`LoadAsset*` / `LoadSubAsset*` / `LoadAllSubAssets*` / `LoadRawFile*` 返回的句柄用完即释；`Instantiate*` 产出的物体随 `Destroy(go)` 自动归还计数；`LoadScene*` 随 `SceneManager.UnloadSceneAsync` 自动归还计数。
3. **同步句柄编译期防误 `await`**：同步 API 仅读本地已就绪资源（不阻塞网络），`Online` 模式可先用 `IsLocallyReady` / `IsLocallyReadyByPrefix` 判断，或直接用 `*Async`。
4. **失败默认静默返回 `Failed` 句柄**：始终通过 `handle.IsSucceed` 判定结果，调试期可开启 `VirtualFileSystem.LogLoadErrors = true` 输出错误日志。
5. **排障零负担**：开发或现场排障时调用 `VFSRuntimeMonitor.SetEnabled(true)`（或在 `vfs_config.xml` 开启 `<EnableRuntimeMonitor>true</EnableRuntimeMonitor>`），点击屏幕顶部胶囊即可查看内存/磁盘/下载/句柄基线 Diff。

---

## 1. 生命周期与全局状态

入口类：`VirtualFileSystem`

| API | 返回值 / 类型 | 说明 |
| :--- | :--- | :--- |
| `InitAsync(Func<VFSDownloadHandle, UniTask> onWeakOnlineUpdateAsync = null, CancellationToken ct = default)` | `UniTask` | 唯一公开无参启动入口：真实后端读取 `StreamingAssets/Nova/vfs_config.xml`；Editor 模拟后端免配置直通；已完成初始化后重复调用打印 Warning 并安全忽略 |
| `PreloadResidentShadersAsync(bool warmUpVariants = true, CancellationToken ct = default)` | `UniTask` | 手动预加载并可选预热常驻着色器包（适用于 `AutoLoadResidentShaders = false` 的高级启动流） |
| `Shutdown()` | `void` | 关闭 VFS、释放后端资源、中止在途任务并关闭监控面板 |
| `IsInitialized` | `bool` | 是否已完成初始化 |
| `CurrentPlayMode` | `VFSPlayMode` | 当前运行模式（`Standalone` / `WeakOnline` / `Online`） |
| `IsFallbackOffline` | `bool` | `WeakOnline` 启动热更失败/跳过后是否已安全回退到本地完整旧版 |
| `CurrentManifestVersion` | `string` | 当前生效的资源版本号（`ResVersion`） |
| `LogLoadErrors` (`get` / `set`) | `bool` | 是否自动打印资源加载失败日志（默认 `false`） |
| `IdleUnloadDelaySeconds` (`get` / `set`) | `float` | 0 引用包空闲自动卸载延迟秒数（`> 0` 自动启用内置轮询，`<= 0` 关闭） |
| `SetIdleUnloadDelay(float delaySeconds)` | `void` | 同 `IdleUnloadDelaySeconds` setter，支持运行期动态调整 |

---

## 2. 查询与目录枚举

入口类：`VirtualFileSystem`

| API | 返回值 | 说明 |
| :--- | :--- | :--- |
| `Contains(string vfsPath)` | `bool` | 检查虚拟路径是否存在于当前清单 |
| `Contains(VFSAssetReference reference)` | `bool` | 检查弱引用（自动按普通资产 / 场景 / Raw 种类匹配）是否存在 |
| `Contains<T>(VFSAssetReference<T> reference)` | `bool` | 检查强类型资产弱引用是否存在 |
| `IsLocallyReady(string vfsPath)` | `bool` | 检查目标资产及其全部依赖包是否已在本地就绪（可安全同步加载） |
| `IsLocallyReady(VFSAssetReference reference)` | `bool` | 检查弱引用对应资产及依赖是否已在本地就绪 |
| `IsLocallyReady<T>(VFSAssetReference<T> reference)` | `bool` | 检查强类型弱引用对应资产及依赖是否已在本地就绪 |
| `IsLocallyReadyByPrefix(string vfsFolderPrefix, bool recursive = true)` | `bool` | 检查指定虚拟目录/磁盘前缀下全部资产及依赖包是否均已本地就绪（前缀无匹配资产时返回 `false`） |
| `GetAssetPaths(string vfsFolderPrefix, bool recursive = true)` | `IReadOnlyList<string>` | 按目录前缀枚举全部资产逻辑路径（去重、按字典序返回；传空串枚举全部） |

---

## 3. 普通资产与子资产加载

入口类：`VirtualFileSystem`（返回句柄均实现 `IDisposable` 与 `Release()`；当目标类型为 `Component` 时自动按 Prefab 加载并取根组件，双后端一致）

| 场景 | 同步 API（不可 `await`） | 异步 API（可 `await` / 协程 / `OnCompleted` / `Cancel`） |
| :--- | :--- | :--- |
| **路径加载（泛型）** | `LoadAsset<T>(string vfsPath)` → `AssetHandle<T>` | `LoadAssetAsync<T>(string vfsPath)` → `AsyncAssetHandle<T>` |
| **路径加载（非泛型 / 动态 `Type`）** | `LoadAsset(string vfsPath)` → `AssetHandle`<br>`LoadAsset(string vfsPath, Type assetType)` → `AssetHandle` | `LoadAssetAsync(string vfsPath)` → `AsyncAssetHandle`<br>`LoadAssetAsync(string vfsPath, Type assetType)` → `AsyncAssetHandle` |
| **弱引用加载（泛型）** | `LoadAsset<T>(VFSAssetReference<T> reference)` → `AssetHandle<T>` | `LoadAssetAsync<T>(VFSAssetReference<T> reference)` → `AsyncAssetHandle<T>` |
| **弱引用加载（非泛型 / 动态 `Type`）** | `LoadAsset(VFSAssetReference reference)` → `AssetHandle`<br>`LoadAsset(VFSAssetReference reference, Type assetType)` → `AssetHandle` | `LoadAssetAsync(VFSAssetReference reference)` → `AsyncAssetHandle`<br>`LoadAssetAsync(VFSAssetReference reference, Type assetType)` → `AsyncAssetHandle` |
| **单个子资产（如 Sprite 切片）** | `LoadSubAsset<T>(string vfsPath, string subAssetName)` → `AssetHandle<T>`<br>`LoadSubAsset(string vfsPath, string subAssetName, Type assetType = null)` → `AssetHandle` | `LoadSubAssetAsync<T>(string vfsPath, string subAssetName)` → `AsyncAssetHandle<T>`<br>`LoadSubAssetAsync(string vfsPath, string subAssetName, Type assetType = null)` → `AsyncAssetHandle` |
| **全部同类型子资产** | `LoadAllSubAssets<T>(string vfsPath)` → `SubAssetsHandle<T>`<br>`LoadAllSubAssets<T>(VFSAssetReference reference)` → `SubAssetsHandle<T>` | `LoadAllSubAssetsAsync<T>(string vfsPath)` → `AsyncSubAssetsHandle<T>`<br>`LoadAllSubAssetsAsync<T>(VFSAssetReference reference)` → `AsyncSubAssetsHandle<T>` |

---

## 4. 预制体托管实例化与销毁

入口类：`VirtualFileSystem`（产出的实例自动托管引用计数，销毁时直接调用 `Destroy(go)` 或 `ReleaseInstance(...)` 即可归还计数；异步加载完成前 `Cancel()` 不产生孤儿物体）

| 目标类型 | 同步 API | 异步 API |
| :--- | :--- | :--- |
| **`GameObject`（路径）** | `Instantiate(string vfsPath, Transform parent = null, bool worldPositionStays = false)` → `GameObject`<br>`Instantiate(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)` → `GameObject` | `InstantiateAsync(string vfsPath, Transform parent = null, bool worldPositionStays = false)` → `AsyncInstantiateHandle`<br>`InstantiateAsync(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)` → `AsyncInstantiateHandle` |
| **`GameObject`（弱引用）** | `Instantiate(VFSAssetReference<GameObject> reference, Transform parent = null, bool worldPositionStays = false)` → `GameObject`<br>`Instantiate(VFSAssetReference<GameObject> reference, Vector3 position, Quaternion rotation, Transform parent = null)` → `GameObject` | `InstantiateAsync(VFSAssetReference<GameObject> reference, Transform parent = null, bool worldPositionStays = false)` → `AsyncInstantiateHandle`<br>`InstantiateAsync(VFSAssetReference<GameObject> reference, Vector3 position, Quaternion rotation, Transform parent = null)` → `AsyncInstantiateHandle` |
| **强类型 `Component`（路径）** | `Instantiate<T>(string vfsPath, Transform parent = null, bool worldPositionStays = false)` → `T`<br>`Instantiate<T>(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)` → `T` | `InstantiateAsync<T>(string vfsPath, Transform parent = null, bool worldPositionStays = false)` → `AsyncInstantiateHandle<T>`<br>`InstantiateAsync<T>(string vfsPath, Vector3 position, Quaternion rotation, Transform parent = null)` → `AsyncInstantiateHandle<T>` |
| **强类型 `Component`（弱引用）** | `Instantiate<T>(VFSAssetReference<T> reference, Transform parent = null, bool worldPositionStays = false)` → `T`<br>`Instantiate<T>(VFSAssetReference<T> reference, Vector3 position, Quaternion rotation, Transform parent = null)` → `T` | `InstantiateAsync<T>(VFSAssetReference<T> reference, Transform parent = null, bool worldPositionStays = false)` → `AsyncInstantiateHandle<T>`<br>`InstantiateAsync<T>(VFSAssetReference<T> reference, Vector3 position, Quaternion rotation, Transform parent = null)` → `AsyncInstantiateHandle<T>` |
| **显式释放销毁** | `ReleaseInstance(GameObject instance)` / `ReleaseInstance(Component instance)` | 立即归还 VFS 引用计数并销毁物体 |

> **对象池提示**：需要频繁克隆/复用模板时，请使用 `LoadAsset<GameObject>` 手动持有模板句柄再原生 `Object.Instantiate`，不要对未激活的 VFS 托管实例直接调原生 `Object.Instantiate`。

---

## 5. Raw 原始文件加载

入口类：`VirtualFileSystem`（默认仅定位并锁定物理路径，不提前读入内存；返回句柄实现 `IDisposable` 与 `Release()`）

| 同步 API | 异步 API |
| :--- | :--- |
| `LoadRawFile(string vfsPath)` → `RawAssetHandle`<br>`LoadRawFile(VFSRawReference reference)` → `RawAssetHandle` | `LoadRawFileAsync(string vfsPath)` → `AsyncRawAssetHandle`<br>`LoadRawFileAsync(VFSRawReference reference)` → `AsyncRawAssetHandle` |

`RawAssetHandle` / `AsyncRawAssetHandle` 专属读取接口：

| 成员 | 返回值 | 说明 |
| :--- | :--- | :--- |
| `FilePath` | `string` | 本地物理文件路径（可直接传给 SQLite / VideoPlayer / 第三方原生库） |
| `ReadAllBytes(bool cacheInMemory = false)` | `byte[]` | 读取全部字节，可选在资产缓存中保留内存副本 |
| `CacheBytes()` | `byte[]` | 读取并缓存字节到内存（等价于 `ReadAllBytes(cacheInMemory: true)`） |
| `ReadAllText(Encoding encoding = null, bool cacheInMemory = false)` | `string` | 按编码读取文本（默认 UTF-8） |
| `OpenRead()` | `Stream` | 打开只读 `FileStream`，适合大文件流式读取 |

---

## 6. 场景加载

入口类：`VirtualFileSystem`（场景卸载直接调用 Unity 原生 `SceneManager.UnloadSceneAsync(scene)`，VFS 通过 `SceneManager.sceneUnloaded` 自动回收全部依赖包计数，无需手动 `Release()`）

| 同步 API | 异步 API |
| :--- | :--- |
| `LoadScene(string vfsPath, LoadSceneMode mode = LoadSceneMode.Single)` → `SceneHandle`<br>`LoadScene(string vfsPath, LoadSceneParameters parameters)` → `SceneHandle`<br>`LoadScene(VFSSceneReference reference, LoadSceneMode mode = LoadSceneMode.Single)` → `SceneHandle`<br>`LoadScene(VFSSceneReference reference, LoadSceneParameters parameters)` → `SceneHandle` | `LoadSceneAsync(string vfsPath, LoadSceneMode mode = LoadSceneMode.Single, bool allowSceneActivation = true, LocalPhysicsMode physicsMode = LocalPhysicsMode.None)` → `AsyncSceneHandle`<br>`LoadSceneAsync(VFSSceneReference reference, LoadSceneMode mode = LoadSceneMode.Single, bool allowSceneActivation = true, LocalPhysicsMode physicsMode = LocalPhysicsMode.None)` → `AsyncSceneHandle` |

---

## 7. 弱引用与便捷扩展方法

序列化弱引用类型（均仅保存 `GUID` 与可选 `SubAssetName`，不产生硬引用）：
- `VFSAssetReference`（基类）
- `VFSAssetReference<T>`（`where T : UnityEngine.Object`，支持主资产、子资产与 Prefab 根组件）
- `VFSSceneReference`（场景专用）
- `VFSRawReference`（Raw 原始文件专用）

公共只读属性：`Guid`、`SubAssetName`、`HasSubAsset`、`IsValid`。

扩展方法（`VFSAssetReferenceExtensions`，天然 `null` 安全，IDE 自动补全仅展示对应引用类型的合法操作）：

| 接收类型 | 可直接链式调用的扩展方法 |
| :--- | :--- |
| 任意 `VFSAssetReference` | `.Contains()`、`.IsLocallyReady()`、`.CreateDownload()` |
| `VFSAssetReference<T>` | `.LoadAsset()`、`.LoadAssetAsync()`、`.LoadAllSubAssets()`、`.LoadAllSubAssetsAsync()` |
| `VFSAssetReference<GameObject>` | `.Instantiate(parent, worldPositionStays)`、`.Instantiate(pos, rot, parent)`<br>`.InstantiateAsync(parent, worldPositionStays)`、`.InstantiateAsync(pos, rot, parent)` |
| `VFSAssetReference<T>` (`T : Component`) | `.Instantiate(parent, worldPositionStays)`、`.Instantiate(pos, rot, parent)`<br>`.InstantiateAsync(parent, worldPositionStays)`、`.InstantiateAsync(pos, rot, parent)` |
| `VFSSceneReference` | `.LoadScene(mode)`、`.LoadScene(parameters)`、`.LoadSceneAsync(mode, allowSceneActivation, physicsMode)` |
| `VFSRawReference` | `.LoadRawFile()`、`.LoadRawFileAsync()` |

---

## 8. 批量预下载与进度控制

### 创建下载批次（`VirtualFileSystem`）

| API | 说明 |
| :--- | :--- |
| `CreateDownload(string vfsPath)` / `CreateDownload(IEnumerable<string> vfsPaths)` | 为指定路径（含全部依赖包）创建批量下载句柄 |
| `CreateDownload(VFSAssetReference reference)` / `CreateDownload(IEnumerable<VFSAssetReference> references)` | 为指定弱引用（含全部依赖包）创建批量下载句柄 |
| `CreateDownloadByPrefix(string vfsFolderPrefix, bool recursive = true)` | 按目录前缀创建批量预下载（如按章节预下 `"Chapter2"`） |
| `CreateDownloadAll()` | 为当前清单中所有尚未在本地就绪的包创建全量下载 |

### 下载句柄（`VFSDownloadHandle`）

| 分类 | 成员 | 说明 |
| :--- | :--- | :--- |
| **下载前预估** | `PendingPackageCount`、`TotalCount`、`TotalBytes` | 可在 `Start()` 前读取用于展示更新弹窗与大小提示 |
| **实时状态** | `Status`、`Error`、`IsDone`、`IsSucceed`、`IsPaused`、`CompletedCount`、`DownloadedBytes`、`Progress`、`SpeedBytesPerSecond` | 进度与实时速率（自动扣除暂停时长） |
| **控制与等待** | `Start()`、`Pause()`、`Resume()`、`Cancel()`、`Completed` 事件、`await dl`、`ToUniTask(CancellationToken ct = default)` | 支持自适应 HTTP 206 断点续传与 200 流式降级 |

---

## 9. 内存回收、磁盘缓存与工具

| API | 返回值 | 说明 |
| :--- | :--- | :--- |
| `VirtualFileSystem.UnloadUnusedAsync(bool unloadUnityUnusedAssets = false)` | `UniTask` | 立即卸载全部零引用（非常驻、非加载中）资源包，可选触发 `Resources.UnloadUnusedAssets()` |
| `VirtualFileSystem.TickIdleUnload()` | `void` | 手动执行一次空闲超时回收检查（设置 `IdleUnloadDelaySeconds > 0` 后通常无需手动调用） |
| `VirtualFileSystem.GetPersistentCacheSizeBytes()` | `ulong` | 同步统计持久化目录（`AssetFiles`）占用的总字节数 |
| `VirtualFileSystem.RefreshDiskCoverageAsync(CancellationToken ct = default)` | `UniTask<VFSDiskCoverageSnapshot>` | 后台线程异步统计清单本地覆盖率（随包 / 持久化 / 缺失）与可清理空间（不阻塞主线程） |
| `VirtualFileSystem.ClearUnusedCacheAsync()` | `UniTask` | 异步清理非当前版本及同 `AppVersion` 离线回退版本所需的旧包、旧清单与残留断点（自动保护在途下载与锁定包） |
| `VirtualFileSystem.ClearAllCacheAsync()` | `UniTask` | 异步清空全部未锁定且非在途的持久化缓存 |
| `VFSUtility.FormatBytes(ulong bytes)` | `string` | 将字节数格式化为可读字符串（如 `"12.45 MB"`） |
| `VFSUtility.NormalizeVfsPath(string path)` | `string` | 规范化虚拟路径（统一正斜杠、去除首尾与连续斜杠） |
| `VFSUtility.ComputeMd5Hex(...)` / `ComputeFileMd5HexAsync(...)` | `string` / `UniTask<string>` | 同步/后台线程 MD5 计算工具 |

---

## 10. 运行时监控与诊断快照

### 监控面板控制（`VFSRuntimeMonitor`）

| API | 说明 |
| :--- | :--- |
| `SetEnabled(bool enabled)` | 开启/关闭游戏内深色 DevTools 监控面板（默认关闭零开销；开启后自动联动 Basic 句柄追踪与健康流水，顶部显示悬浮胶囊） |
| `Show()` / `Hide()` / `Toggle()` | 展开完整窗口 / 折叠回顶部胶囊 / 切换展开状态 |
| `MarkBaseline()` / `ClearBaseline()` | 标记/清除句柄泄漏对比基线（切场景前后点一次即可标红新增未释放句柄） |
| `ClearEvents()` | 清空监控健康流水记录 |
| `IsEnabled` / `IsExpanded` / `IsVisible` / `HasBaseline` | 只读状态属性 |

### 全景诊断快照（`VirtualFileSystem.CaptureDiagnosticsSnapshot()` → `VFSRuntimeSnapshot`）

| 快照字段 | 包含的关键信息 |
| :--- | :--- |
| 基础运行态 | `IsInitialized`、`BackendName`、`PlayMode`、`AppVersion`、`ManifestVersion`、`IsFallbackOffline`、`IdleUnloadDelaySeconds`、`IsDiagnosticsActive`、`HasBaseline` |
| `Packages` (`VFSPackageSnapshot`) | `PackageName`、`PackageType`、`Status`、`RefCount`、`Size`、`.pkg` 来源 `Source`、`IsResident`、`IdleSeconds`、`IdleUnloadRemainingSeconds`、下游 `Dependencies` 与上游反向持有链 `HeldBy` |
| `Assets` (`VFSAssetSnapshot`) | `VfsPath`、`Guid`、`Kind`、`PackageName`、`Status`、`RefCount` |
| `Scenes` (`VFSSceneSnapshot`) | `VfsPath`、`SceneName`、`PackageName`、`Status` |
| `Handles` (`VFSHandleSnapshot`) | `HandleId`、`OperationKind`、`IsAsync`、`VfsPath`、`PackageName`、`TargetTypeName`、`Status`、`AliveSeconds`、`InstanceName`、`InstanceActive`、`IsNewSinceBaseline`（仅 Monitor 开启时采集） |
| `DiskCoverage` (`VFSDiskCoverageSnapshot`) | `IsComputed`、`TotalManifestPackages`/`Bytes`、`BuildInPackages`/`Bytes`、`PersistentActivePackages`/`Bytes`、`MissingPackages`/`Bytes`、`LocalReadyPackages`/`Bytes`/`Ratio`、`PersistentTotalBytes`、`PersistentReclaimableBytes`/`FileCount`、`PersistentDownloadTempBytes`、`Packages` |
| `Downloads` (`VFSDownloadStateSnapshot`) | `CanDownload`、`SupportsRangeResume`、`ActiveBatchCount`、`InFlightPackageCount`、`TotalSpeedBytesPerSecond`、`Batches`、`InFlightPackages` |
| `RecentEvents` (`VFSDiagnosticEvent`) | `SequenceId`、`RealtimeSeconds`、`TimestampLocal`、`Level`、`Category`、`Message`（仅 Monitor 开启时采集） |

---

## 11. 句柄公共能力速查

| 句柄类型 | 核心结果属性 | 释放方式 | 异步控制（`await` / `Progress` / `Cancel` / `OnCompleted` / 协程） |
| :--- | :--- | :--- | :---: |
| `AssetHandle` / `AssetHandle<T>` | `Asset` | `using` / `Release()` | 不支持（编译期防误 `await`） |
| `SubAssetsHandle<T>` | `Assets`、`TryGet(name, out asset)` | `using` / `Release()` | 不支持 |
| `RawAssetHandle` | `FilePath`、`ReadAllBytes`、`ReadAllText`、`OpenRead`、`CacheBytes` | `using` / `Release()` | 不支持 |
| `SceneHandle` | `Scene` | `SceneManager.UnloadSceneAsync` 自动回收 | 不支持 |
| `AsyncAssetHandle` / `AsyncAssetHandle<T>` | `Asset` | `using` / `Release()` | 支持 |
| `AsyncSubAssetsHandle<T>` | `Assets`、`TryGet(name, out asset)` | `using` / `Release()` | 支持 |
| `AsyncRawAssetHandle` | `FilePath`、`ReadAllBytes`、`ReadAllText`、`OpenRead`、`CacheBytes` | `using` / `Release()` | 支持 |
| `AsyncInstantiateHandle` / `AsyncInstantiateHandle<T>` | `Instance`（泛型另含 `GameObject`） | `Destroy` / `ReleaseInstance` 自动回收 | 支持 |
| `AsyncSceneHandle` | `Scene`、`AllowSceneActivation` | `SceneManager.UnloadSceneAsync` 自动回收 | 支持 |

> 所有句柄均提供公共状态属性：`IsValid`、`IsDone`、`IsSucceed`、`Status`（`VFSStatus`）、`Error`。
