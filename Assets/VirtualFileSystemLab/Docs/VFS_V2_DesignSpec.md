# VirtualFileSystem V2 架构设计规格书

> **框架定位**：面向 Unity 2022.3 LTS（C# 9.0）的轻量、低侵入虚拟文件系统与资源热更框架。  
> **目标平台**：Windows PC 主力运行。  
> **工程隔离**：`Assets/VirtualFileSystem/` 为 100% 纯净可导出包（零测试代码、零测试夹具）；验证工程、夹具资产与自动化回归均隔离于 `Assets/VirtualFileSystemLab/`。  
> **命名空间与程序集**：`Nova.VFS`（`Nova.VirtualFileSystem`） / `Nova.VFS.Editor`（`Nova.VirtualFileSystem.Editor`）。

---

## 1. 核心架构与设计原则

1. **配置极简、加载无感**：资产只需组织在虚拟目录树内，依赖分析、场景隔离、Raw 识别、自动分包与 SBP 构建全部自动完成；业务层通过静态 API（`VirtualFileSystem`）或 Inspector 弱引用（`VFSAssetReference<T>` 及其扩展方法）加载，无需感知 AssetBundle。
2. **全链路结构统一、产物与模式解耦**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用 **100% 同一套目录结构**；同一份产物通过 `StreamingAssets/Nova/vfs_config.xml` 在启动时自由切换 `Standalone`（纯离线）、`WeakOnline`（弱联网）或 `Online`（强联网）。
3. **现代异步内核**：基于 `UniTask` + `CancellationToken` + `VFSSharedAsyncGate` 多等待者扇出，彻底消除碎片化状态机与同步阻塞风险。
4. **控制权归属业务**：应用版本与资源版本号由业务自主决定；初始化与热更绝不擅自删除本地旧包；所有加载错误默认静默返回 `Failed` 句柄（按需开启日志）。

```mermaid
flowchart TD
    Biz["业务层调用"] --> Facade["VirtualFileSystem 静态入口"]
    Biz --> Ref["VFSAssetReference / SceneRef / RawRef (GUID)"]
    Ref --> Facade

    Facade --> Backend{"运行后端"}
    Backend -->|"Editor 模拟（免配置直通）"| EdBack["EditorAssetDatabaseBackend"]
    Backend -->|"Player / Editor 真实 AB"| Cfg["VFSBootConfigLoader (StreamingAssets/Nova/vfs_config.xml)"]
    Cfg --> RtBack["RuntimeBundleBackend"]

    RtBack --> Init["VFSInitializer (Standalone / WeakOnline / Online)"]
    RtBack --> ResMgr["VFSResourceManager (资产缓存 / VFSPackageStore / VFSSceneLoader)"]
    RtBack --> DlMgr["VFSDownloadManager (共享下载消费者计数 / 暂停恢复)"]

    Init --> Manifest["VFSManifest (v1 二进制清单 + 双表 O1 索引)"]
    Init --> Storage["IFileStorage / WindowsFileStorage (AssetFiles > StreamingAssets, 校验缓存)"]
    Init --> Remote["IRemoteFileSource / HttpRemoteFileSource (Range 206 / 流式 200)"]

    ResMgr --> Storage
    ResMgr --> DlMgr
    ResMgr --> Monitor["VFSRuntimeMonitor + VFSDiagnosticsTracker (深色 IMGUI 监控 / 句柄追踪)"]
    DlMgr --> Remote
    DlMgr --> Storage
```

---

## 2. 编辑器工具与资产配置现状

顶部菜单 `VFS/` 仅提供 1 个正式入口 `VFS/虚拟文件系统`（另在 Lab 中提供 1 个开发验收入口 `VFS/构建真机验证 Player`）：

### 2.1 资源浏览窗口（`VFSBrowser`，菜单 `VFS/虚拟文件系统`）
- **纯粹的目录树配置视图**：顶部工具栏为新建磁盘（`+`）、搜索框与右侧 **Editor 后端切换图标**（`d_SignalReceiver Icon`，默认 `AssetDatabase` 模拟，点击橙色高亮切换为真实 AB / 远端，状态按项目路径存于 `EditorPrefs`，不污染版本控制）以及 **构建与分析窗口入口按钮**（`overlays/toolstoggle`，点击打开 `VFSAnalysisWindow`）。
- **三类目录节点与最小 XML 持久化**：
  - `Disk`：虚拟磁盘根容器，每盘独立保存为扁平 `Depth` 列表 XML（`Assets/VFS/{DiskName}.xml`，根标签 `<VFSDisk>`），多人分盘协同零冲突；无内置默认磁盘，全部磁盘按字典序排列并支持自由重命名与删除（0 磁盘时在树区显示居中引导提示）。
  - `VirtualFolder`：手动虚拟子目录；创建/重命名自动防重名追加 `(1)`。
  - `ReferenceFolder`：挂载 Unity 物理目录，由 `VFSAssetSyncPostprocessor` 按变更路径相关性过滤无关资产改动并增量同步物理目录增删改移，子节点在树中只读受保护。
  - 仅纯虚拟节点持久化 `Name`，所有绑定物理资产与引用目录的节点**仅保存 `Guid`**，由 `AssetDatabase` 实时反查（物理删除标红 `Missing`）；同 GUID 允许挂多条虚拟路径（构建自动去重零冗余）；同目录重名标红告警并提供底部 `Fix` 定位。
- **子资产展开预览**：包含子资产的节点（如 Multiple `Sprite`）在树中支持只读展开预览，双击定位具体子资产，右键复制主资产路径。
- **单文件细粒度 RawFile（`VFSRawMode`）**：
  - Unity 不可导入的 `DefaultAsset`（`.bin`、`.dat`、`.db`、`.sqlite`、`.zip` 等）自动锁定为 `RawFile`；
  - Unity 原生可导入资产（手动节点与 `ReferenceFolder` 子节点均支持，引用目录内按 GUID 稀疏持久化）可通过右键 `Raw Mode` 配置三态：
    - `Asset (Default)`：仅作 Unity 资产进 AB；
    - `Raw Only`：仅导出原字节为 `RawFile`（忽略所在目录 `MergeBundle`）；
    - `Asset + Raw`：正常进 AB（保留于 `MergeBundle`）并额外导出一份 `RawFile`，**同一路径与 GUID 同时支持 `LoadAsset` 和 `LoadRawFile`**（底层由清单双表 `(Path, Kind)` / `(Guid, Kind)` 索引分流）。
- **路径寻址契约**：`{DiskName}/{SubFolder}/{AssetName}`（无扩展名，不区分大小写，运行时 O(1) 查找）。

### 2.2 弱引用与首包强引用审计
- **弱引用类型**：`VFSAssetReference<T>`、`VFSAssetReference`、`VFSSceneReference`、`VFSRawReference`。仅序列化 `Asset GUID + 可选 subAssetName`，不产生硬引用；相等性比较包含引用种类（`Asset` / `Scene` / `RawFile`），同 GUID 混合集合互不碰撞；自定义绘制器在右侧 Picker 圆点处垫淡绿色底色以与原生强引用区分，数组/`List` 元素省略无意义的 GUID 标签并铺满整行；点击字段同时联动 Ping 定位 Project 原资产与已打开的 `VFSBrowser` 目录树节点；内置 VFS 目录树选择窗（`VFSAssetPickerWindow`），支持主/子资产拖拽与未入库资产下拉选择已有虚拟磁盘加入（同盘子树已有该 GUID 时自动就地升级 `AssetAndRaw`）。
- **首包强引用告警（`VFSReferenceAuditUtility`）**：分析与构建时扫描 `EditorBuildSettings.scenes`（启用场景）与 `Assets/**/Resources/` 依赖链，发现强引用 VFS 资产时明确告警并支持定位，不做隐式改写。

### 2.3 构建与分析窗口（`VFSAnalysisWindow`，由 `VFSBrowser` 工具栏按钮打开）
- **Tab 0「构建与部署」（`VFSBuildDeployPanel`）**：
  1. **构建配置**：快捷同步编辑 `应用版本 (AppVersion)`（即 `PlayerSettings.bundleVersion`）、手动输入 `资源版本 (ResVersion)`（实时校验格式与防覆盖拦截）、并列提供 **「试算分析（HH:mm:ss）」** 与 **「一键构建资源包」**。
  2. **差量导出**：恒定高度区域，按 **`应用`** → **`基准` → `目标`** 实时预览变更包数与体积，点击 **`差量导出 ▾`** 导出文件夹或 `.zip`。
  3. **历史版本**：跨全部应用版本列出历史构建（5 列均支持表头排序，各应用最新版带绿点标识）；行内提供 **`全量导出 ▾`**（文件夹 / `.zip` / 覆盖到 `StreamingAssets`）与 **`删除版本`**（采用 Fail-Closed 策略自动回收零引用孤儿 `.pkg`）。
  4. **底部随包状态条**：实时展示 `StreamingAssets/Nova/{Platform}/` 状态，附 **`清空随包`** 与 **`打开`**（与 `vfs_config.xml` 平级隔离，绝不误删启动配置）。
- **Tab 1「依赖与分包分析」（`VFSAnalysisPanel`）**：
  - 展示 KPI 摘要、包分类构成（含 `SceneExcl` 场景独占拆包，点击联动筛选）、4 色堆叠包体积分布图、首包强引用告警，以及可排序包表与虚拟滚动详情检视器（包含资产/内联列表支持多维排序与按类型体积占比芯片筛选，上下游依赖链支持排序与一键跳转）。
- **Tab 2「启动配置」（`VFSBootConfigPanel`）**：
  - 可视化编辑 `Assets/StreamingAssets/Nova/vfs_config.xml` 中的 `<Boot>` 底层参数（`PlayMode`、`RemoteBaseUrl`、`AppendPlatformAndAppVersion`、`MaxConcurrentDownloads`、`AutoLoadResidentShaders`、`WarmUpShaderVariants`），支持脏标记显式保存、最终请求 URL 实时预览与内联校验；`Standalone` 模式下仍允许预填并保留远端参数作为备用，便于交付包现场仅改 `PlayMode` 切为联网热更；保存时 `<Runtime>` 节点按代码默认值输出。

---

## 3. 自动分包算法与定稿依据

分包器 `VFSBundleGrouper` 基于独立 UPM 包 `com.unity.scriptablebuildpipeline`（不引入 Addressables），原生划分三类一等包：**`AssetBundle` / `SceneBundle` / `RawFile`**。

### 3.1 分包规则（默认常量：`2MB / 512KB / 8桶 / 超大场景 64MB`，支持 `VFSBuildPipeline.SetGroupingOptions` 调整）
- **预估体积口径**：`DependencyGraphBuilder` 对经 Importer 转码的资产（贴图、模型、音频、Shader、视频等）通过 `AssetDatabaseExperimental` 优先读取当前激活平台在 `Library/Artifacts/` 下的导入产物总大小（缺失时回退源文件大小）；`RawFile` 与 `.unity`/`.prefab`/`.mat`/`.asset` 等原生序列化资产取 `Assets/` 文件大小。
1. **RawFile**：强制 `1 文件 = 1 RawFile`，稳定命名 `raw_<guid>`（`AssetAndRaw` 模式同时参与正常 AB / `MergeBundle` 分包）。
2. **Scene（`.unity`）**：强制 `1 场景 = 1 SceneBundle`，绝不与普通资产混包。当 `SceneBundle` 的独占内联预估体积 **`≥ 64MB`** 时，自动触发单轮快照纯叶子二次拆分（零冗余、零造环、卸载生命周期随场景）：单文件 `≥ 16MB` 独立成包（`scene_excl_large_<guid>`），其余中小纯叶子按 `MD5(sceneGuid)` 作用域 + 物理目录聚包（`< 2MB` 碎目录保留内联，`≥ 128MB` 超重目录按 GUID 哈希拆入固定 8 桶）。
3. **常驻系统包**：
   - Unity 内置 Shader：SBP `CreateBuiltInShadersBundle` → `vfs_builtin_shaders`；
   - 自定义 Shader：按 GUID 排序自动收集依赖链中 `.shader` / `.shadergraph` / `.compute` / `.shadervariants` → `vfs_custom_shaders`；
   - 脚本元数据：SBP `CreateMonoScriptBundle` → `vfs_monoscripts`。
4. **显式普通资产**：默认 `1 显式资产 = 1 AssetBundle`（基于 GUID 命名，零热更抖动）；文件夹节点可右键启用 **「合并打包（Merge Bundle）」**（自动排除 Scene、RawFile 与 Shader）。
5. **资产级真环**：通过 **Tarjan 强连通分量（SCC）** 将互引团合并进同一包并锁定为不可拆分的原子单元，根除资产级死循环。
6. **隐式依赖资产**（DFS 遇其他已分配包即截断）：
   - **独占依赖**（仅被 1 个包引用）：直接内联进引用包；
   - **共享依赖**（被 ≥2 个包引用，含常驻 Shader 包统计，严格零冗余）：
     - 单文件 **`≥ 2MB`**：按自身 GUID 独立成包；
     - 其余按 **Unity 物理目录路径** 聚包（不跨目录向上猜测归并，杜绝跨模块污染）；
     - 所在目录总重 **`< 512KB`** 且无对外普通 Bundle 依赖的**纯叶子共享资产**：按资产 GUID 确定性 FNV-1a 哈希 `StableHash(guid) % 8` 归入 **8 个固定桶**（`vfs_shared_tiny_00..07`），移动/重命名零跳桶、数学上零造环；
   - 构建前执行 **Bundle 级 DAG 拓扑环检测与自动破环**（保护常驻包与 SCC 原子单元不拆，结束后强制校验终态严格无环，发现残环立即阻断构建）；
   - SBP 生成的 `link.xml` 自动同步至 `Assets/VFS/Generated/link.xml`（内容未变不覆写磁盘），供 IL2CPP Managed Code Stripping 读取。

### 3.2 定稿依据（大型 3D 工程实测压测数据）
测试样本：26 个场景 + 22 个 UI 预制体 + 715 个音效（763 显式资产，全图可达 **12,384 资产 / 22.64 GB**）：

| 参数组合（大单包 / 纯叶子阈值 / 桶数） | 总包数 | 共享包 | 大单包 | 目录包 | 叶子桶 | 叶子桶总重 | 最大叶子桶 | 最大目录包 | 环路数 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `2MB / 128KB / 8桶` | 1,791 | 1,027 | 712 | 307 | 8 | 1.37 MB | 377.2 KB | 147.47 MB | 0 |
| **`2MB / 512KB / 8桶`（定稿）** | **1,765** | **1,001** | **712** | **281** | **8** | **10.55 MB** | **2.45 MB** | **147.47 MB** | **0** |
| `2MB / 1MB / 8桶` | 1,751 | 987 | 712 | 267 | 8 | 21.00 MB | 4.59 MB | 147.47 MB | 0 |
| `4MB / 512KB / 8桶` | 1,571 | 807 | 499 | 299 | 8 | 9.43 MB | 1.61 MB | 180.72 MB | 1 |

- **`2MB` 独立阈值**：`[2MB, 4MB)` 区间内 **91.5%** 为 2K 共享贴图；放宽至 `4MB` 会使巨型目录包翻倍并诱发环路，`2MB` 精准隔离全部 2K 共享贴图。
- **`512KB / 8桶`**：单桶落于 `718 KB ~ 2.45 MB`（22~42 资产/桶），处于明显收益拐点且 `< 512KB` 碎目录残留为 0。

---

## 4. 版本控制、统一目录结构与构建归档

### 4.1 业务自主版本规则
- **应用版本（`AppVersion`）**：原样采用 `Application.version` / `PlayerSettings.bundleVersion`（仅校验安全路径字符 `[A-Za-z0-9._-]`，1~64 位，禁止 `..` 与末尾 `.`），写入二进制清单头（格式 v1）。运行时加载持久化或远端清单时强校验 `AppVersion` 匹配，不匹配则安全拦截并回退随包清单。
- **资源版本（`ResVersion`）**：由业务每次构建显式输入（禁止默认覆盖已有同名历史版本）。同应用版本下**持久化目录永远优先于随包目录**（不比较构建时间戳，天然支持离线升级与离线回退）。
- **可追溯构建报告**：每次构建在 `Manifest/<ResVersion>/vfs_manifest_report.xml`（UTF-8 编码）头部记录 `AppVersion`、`ResVersion`、`BuildTime="yyyyMMdd-HHmmss"` 与构建机器码 `BuildMachineId`（不写入运行时 `.bin`，保障跨机二进制哈希确定性）。

### 4.2 全链路统一目录结构
SBP 中间缓存隔离于 `VFSBuild/_BundleCache/{Platform}/`；**构建仓库（`VFSBuild/{Platform}/{AppVersion}/`）、远端 HTTP、随包目录（`StreamingAssets/Nova/{Platform}/`）、持久化目录（`<AppRoot>/AssetFiles/`）与导出包均采用同一套结构**：

```text
<Root>/
├── version.txt                       # 当前激活的 ResVersion 指针（单文件原子切换）
├── Manifest/
│   ├── <ResVersion_1>/               # 多版本清单可并存，互不覆盖；改 version.txt 即秒回退/前进
│   │   ├── vfs_manifest.bin
│   │   ├── vfs_manifest.hash
│   │   └── vfs_manifest_report.xml   # 仅构建仓库与导出包携带
│   └── <ResVersion_2>/
└── Packages/                         # 多版本共享 .pkg 池（按 MD5 命名去重）
    └── <PackageName>_<MD5>.pkg
```

- **双目录联合读原则**：运行期始终采用 `AssetFiles 优先 + StreamingAssets 兜底` 联合读取，绝不做首启全量拷贝，避免双倍磁盘空间与首启卡顿。

---

## 5. 对外公开 API 与运行时机制

### 5.1 核心 API 契约（`VirtualFileSystem` 与 `VFSAssetReferenceExtensions`）
- **同步与异步句柄分离**：同步句柄无 `GetAwaiter`（编译期杜绝误 `await`）；池化状态 + `generation` 令牌防重复释放或悬空访问；除场景外均实现 `IDisposable` + `Release()`；异步加载失败自动归还临时依赖包与消费者 `RefCount`，确保失败句柄零泄漏。
- **配置化无参初始化与查询**：
  - 唯一公开初始化入口 `InitAsync(Func<VFSDownloadHandle, UniTask> onWeakOnlineUpdateAsync = null, CancellationToken ct = default)`：真实后端自动读取并 Fail-Loud 校验 `StreamingAssets/Nova/vfs_config.xml`（含 `<Boot>` 启动不可变参数与 `<Runtime>` 运行期默认参数，兼容 UTF-8 BOM）；Editor `AssetDatabase` 模拟后端免配置直通；已完成初始化后重复调用打印 Warning 并安全忽略，初始化进行中并发重入抛 `InvalidOperationException`。
  - 运行期动态可调：`LogLoadErrors`（默认 `false`）、`IdleUnloadDelaySeconds`（默认 `0`，> 0 自动启用内置轻量轮询回收）、`VFSRuntimeMonitor.SetEnabled(bool)` / `Show()` / `Hide()` / `Toggle()`。
  - 辅助查询：`PreloadResidentShadersAsync(...)`、`Shutdown()`、`Contains(...)`、`IsLocallyReady(...)`、`IsLocallyReadyByPrefix(...)`、`GetAssetPaths(prefix, recursive)`。
- **资产、子资产与弱引用扩展**：同步与异步成对提供 `LoadAsset<T>` / `LoadAsset(path/ref, Type)`、`LoadSubAsset<T>` / `LoadSubAsset(path, subName, Type)`、`LoadAllSubAssets<T>`（支持 `Component` 类型自动按 `GameObject` 加载取根组件，与 Editor 模拟后端一致；子资产 `Assets` 底层直接构造真实类型 `T[]` 零重复分配），并配套 `VFSAssetReferenceExtensions` 便捷扩展方法；运行时内部划分为 `VFSPackageStore`、`VFSSceneLoader` 与 `VFSResourceManager`，支持同帧同步接管在途本地异步请求、多依赖中途钉住防误卸载、多消费者共享实时进度与独立取消。
- **预制体双路径实例化**：
  - **路径 1（手动）**：`LoadAsset<GameObject>` + 原生 `Object.Instantiate` + 手动 `Release()`（适合对象池模板）。
  - **路径 2（托管）**：`Instantiate` / `InstantiateAsync`（含强类型组件重载 `Instantiate<T>` / `InstantiateAsync<T>`、`AsyncInstantiateHandle<T>` 与 `ReleaseInstance(Component)`，预检根节点组件防产出孤儿物体）+ 直接 `Destroy(go)` 或 `ReleaseInstance` 自动归还计数；`VFSInstanceReleaser` 对**激活态**误用原生 `Object.Instantiate(go)` 克隆出的物体在 `Awake()` 自动补领独立租约并输出 `Debug.LogWarning`。
- **Raw 原始文件**：`LoadRawFile` / `LoadRawFileAsync` 仅定位路径与锁定引用（不主动读入内存）；句柄统一提供 `FilePath`、`ReadAllBytes(cacheInMemory)`、`ReadAllText(encoding, cacheInMemory)`、`OpenRead()`、`CacheBytes()`。
- **场景加载**：`LoadScene` / `LoadSceneAsync`（对标原生 `AllowSceneActivation`、`Progress`、`Scene`、`Cancel()`；依赖阶段取消直接中止，进入原生阶段后 `Additive` 放行并自动卸载，`Single` 放行激活以解锁异步场景队列、句柄置 `Canceled` 但无法阻止该场景激活）；场景释放由 `SceneManager.sceneUnloaded` 按精确 `Scene` 实例自动回收。
- **下载、内存、缓存与诊断**：
  - 预下载：`CreateDownload(...)` / `CreateDownloadByPrefix(...)` / `CreateDownloadAll()` → `VFSDownloadHandle`（支持 `Pause()` / `Resume()` / `Cancel()` / `Progress` / `SpeedBytesPerSecond`）。
  - 内存与磁盘缓存：`UnloadUnusedAsync(unloadUnityUnusedAssets)`、`TickIdleUnload()`、`GetPersistentCacheSizeBytes()`、`RefreshDiskCoverageAsync()`、`ClearUnusedCacheAsync()`（保护同 `AppVersion` 离线 `version.txt` 指针版本与在途下载，跨 `AppVersion` 失效旧版正常回收）、`ClearAllCacheAsync()`。
  - 运行时全景诊断：`CaptureDiagnosticsSnapshot()` + 游戏内深色 DevTools 监控面板 `VFSRuntimeMonitor`（顶部悬浮胶囊点击展开，详见第 8.1 节）。

### 5.2 三模式边界、不自动删旧包与下载暂停策略
- **`Standalone`（纯离线）**：不联网；优先 `AssetFiles` 完整清单，应用版本不匹配/损坏/缺包时安全回退随包清单，绝不删除持久化文件；本地文件采用 `verified_packages.txt`（`FileName|Size|LastWriteTimeUtcTicks`，原子批量落盘）做快检，坏包自动失效认证并尝试回退随包副本。
- **`WeakOnline`（弱联网 = 启动全量热更 + 运行期纯离线）**：启动于内存校验远端清单，对未命中认证缓存的持久化包并发执行异步 MD5 校验（坏包即删并纳入待下载列表），通过 `OnWeakOnlineUpdateAsync` 交业务控制进度/暂停/跳过；全部新包校验通过并通过全清单认证门禁后才原子切换 `version.txt`；任何失败/断网/跳过均安全回退本地完整旧版（`IsFallbackOffline == true`）并保留 `.download` 断点；进入运行期后禁止网络下载。
- **`Online`（强联网 = 强一致 + 边玩边下）**：启动必须连上远端协商最新清单（失败不降级），仅按版本号缓存 `Manifest/<remoteVersion>/` 而不覆写离线 `version.txt` 指针，保障随时断网切 `WeakOnline` / `Standalone` 仍可回退磁盘既有完整版本；运行期支持预下载与异步边玩边下。
- **全模式不默认自动清理旧包**：确保多模式混切与离线秒级回退不被破坏；旧缓存统一由业务主动调用 `VirtualFileSystem.ClearUnusedCacheAsync()` 掌控。
- **自适应下载暂停与共享消费者计数**：
  - 默认 **HTTP 206 Range 分块续传**：分块写 `.download`，暂停保留断点；探测阶段采用带字节上限的 `BoundedRangeDownloadHandler` 及时中止非 Range 服务端的大包 `200` 响应防 OOM，并自动降级为 **HTTP 200 整包流式写盘**（`DownloadHandlerFile` 恒定低内存，暂停丢弃未完成临时文件并在恢复时重下）；
  - **共享下载消费者计数**：`VFSDownloadHandle` 与 `LoadAssetAsync` 均为同等上游消费者，仅当同一包的所有上游消费者计数归 0 时才真正中止底层 HTTP 请求。

---

## 6. 工程目录与自动化验证体系

```text
Assets/VirtualFileSystem/                       # 100% 纯净可导出框架（零测试/零夹具）
├── Runtime/                                    # Nova.VirtualFileSystem（31 文件）
│   ├── Core/                                   # VirtualFileSystem、VFSBootConfig、VFSInitializer、VFSInitOptions、VFSVersion、Enum
│   ├── Diagnostics/                            # VFSRuntimeMonitor、VFSDiagnosticsTracker
│   ├── Handles/                                # AssetHandles、HandleState、VFSAssetReference、VFSAssetReferenceExtensions、VFSInstanceReleaser
│   ├── Loader/                                 # IVFSBackend、RuntimeBundleBackend、VFSResourceManager、VFSPackageStore、VFSSceneLoader、VFSDiagnosticsSnapshot
│   ├── Manifest/                               # VFSManifest、VFSPackageInfo
│   ├── Remote/                                 # IRemoteFileSource、HttpRemoteFileSource、VFSDownloadManager、VFSDownloadHandle
│   ├── Storage/                                # VFSPaths、IFileStorage、WindowsFileStorage
│   └── Utility/                                # VFSSharedAsyncGate、VFSUtility
└── Editor/                                     # Nova.VirtualFileSystem.Editor（21 文件）
    ├── Backend/                                # EditorAssetDatabaseBackend、VFSEditorBootstrap
    ├── Browser/                                # VFSBrowser、VFSTreeView、VFSAnalysisWindow、VFSAnalysisPanel、VFSBuildDeployPanel、VFSBootConfigPanel
    ├── Build/                                  # DependencyGraphBuilder、VFSBundleGrouper、VFSGroupingModels、VFSBuildPipeline、VFSDeploymentUtility、VFSReferenceAuditUtility
    ├── Config/                                 # VFSEditorPaths、VFSEditorSettings、VFSDiskStore、VFSTreeNode、VFSAssetSyncPostprocessor
    └── Inspector/                              # VFSAssetReferenceDrawer、VFSAssetPickerWindow

Assets/VirtualFileSystemLab/                    # 验证工程与回归套件（不随正式包导出）
├── Docs/                                       # 本设计规格书（VFS_V2_DesignSpec.md）
├── Content/                                    # 12 组固定实景测试资产
├── VFS_TestBoot.unity                          # 独立真机验证专用场景
├── Scripts/                                    # Nova.VirtualFileSystem.TestFixtures（VFSValidationCases、VFSTestBoot）
├── Editor/                                     # Nova.VirtualFileSystem.TestFixtures.Editor（VFSPlayerValidationBuild）
└── Tests/
    ├── EditMode/                               # Nova.VirtualFileSystem.Tests.EditMode（49 条用例 + VFSPlayModeBuildSetup）
    └── PlayMode/                               # Nova.VirtualFileSystem.Tests.PlayMode（66 条用例）
```

### 三层回归防线
1. **离线编译与契约门禁（`Tools/Test-VFSSource.ps1`）**：校验全部 6 个程序集 + Player 条件编译 0 错误，以及 Editor / Player **12/12** 公开 API 与同步/异步句柄编译期契约。
2. **EditMode（49 条）**：覆盖二进制清单与双表索引、启动配置 XML 严格校验与 BOM 兼容、目录树 XML 同步与重名检测、分包精准边界/超大场景纯叶子拆包/SCC 原子破环与终态 DAG 门禁、12 组实景资产分析与强引用审计、隔离 SBP 构建与 `link.xml` 幂等同步、历史归档与 Fail-Closed 孤儿包清理。
3. **PlayMode（66 条）+ 独立真机 `.exe` Player（9/9，共享 `VFSValidationCases`）**：覆盖配置化无参启动与幂等/并发重入、全公开 API（含强类型组件实例化、双表 `Asset+Raw`、子资产、误克隆自愈、多依赖防卸载、并发同步/异步守卫、空闲自动回收、场景取消与 `Shutdown` 交错）、真实本地 `HttpListener` 的 HTTP 206/200 流式降级、共享下载消费者计数、三模式回退与缓存清理保护，以及运行时全景可观测性（关闭零追踪、前置激活、句柄基线 Diff、反向持有链、后台异步磁盘覆盖率与在途下载快照）。

---

## 7. 关键使用边界

> [!IMPORTANT]
> - **切平台出包约定**：分包阈值与分析预估体积优先读取当前激活平台在 `Library/Artifacts/` 下的导入产物大小，执行试算分析或构建资源包前请先切换至目标构建平台。
> - **未激活态原生克隆边界**：对处于未激活态（`activeInHierarchy == false`）的 VFS 托管实例执行 Unity 原生 `Object.Instantiate` 时，克隆体不会当场触发 `Awake()` 补领引用；若原体销毁并执行 `UnloadUnusedAsync()` 后再激活克隆体，克隆体将失去资源依赖。对象池或需克隆场景应使用路径 1 持有模板，或统一调用 `VirtualFileSystem.Instantiate`。

---

## 8. 版本演进与待定增强项

### 8.1 v1.5.0 运行时全景可观测性与监控面板升级（已落地）
1. **定位与边界约束**：
   - 聚焦 Windows PC 商业项目运行期排障，仅以轻量 Runtime 层交付（强化游戏内 IMGUI `VFSRuntimeMonitor` 与公开只读快照 `VFSRuntimeSnapshot`），不新增 Editor 窗口、不导出外部报告；
   - **架构减法红线**：不做 `StackTrace` 采集、不调用 Unity `GetRuntimeMemorySizeLong` 估算内存（仅展示精确 `.pkg` 体积与计数，保障 Editor/Dev/Release 三端口径 100% 一致）、不引入 `ProfilerMarker`、不新增业务全局异常订阅事件、不做弱网/故障模拟注入、不新增 `vfs_config.xml` 配置字段。
2. **启停联动与零开销保证**：
   - 严格随 `VFSRuntimeMonitor` 联动：复用 `vfs_config.xml` `<Runtime><EnableRuntimeMonitor>` 启动默认值与运行期 `VFSRuntimeMonitor.SetEnabled(bool)` 覆盖；
   - 初始化时在 `pending.InitializeAsync(...)` **之前**激活追踪与健康流水，完整捕获启动热更、断网回退与常驻包加载过程；关闭 Monitor 或 `Shutdown()` 时立即清空追踪表、基线与流水缓冲，回归绝对零开销。
3. **四维全景快照（`VFSRuntimeSnapshot`）**：
   - **内存中**：`VFSPackageSnapshot` 扩展来源（`BuildIn`/`Persistent`/`Editor`）、零引用空闲时长与距自动卸载剩余时间、以及**反向持有链 `HeldBy`**（`Resident` / `Asset:<path>` / `Scene:<path>`）；
   - **句柄与泄漏定位（Basic 轻量追踪 + 基线 Diff）**：新增 `VFSHandleSnapshot`，记录活跃句柄 ID、操作类型（`LoadAsset`/`LoadSubAsset`/`LoadAllSubAssets`/`LoadRawFile`/`Instantiate`/`CloneSelfHeal`）、同步/异步、目标类型、存活时长、托管 `GameObject` 名称/激活态及 `IsNewSinceBaseline` 标红标记；支持在 Monitor 内一键 `Mark Baseline` / `Only New` 定位跨场景残留句柄；
   - **磁盘中（后台异步统计 + 单飞去重）**：新增 `VFSDiskCoverageSnapshot`，在后台线程池统计清单包本地就绪分布（随包 `StreamingAssets` / 持久化 `AssetFiles` / 远端缺失）与持久化目录拆解（当前清单活跃占用 vs 可清理旧包与 `.download` 断点），彻底消除原 Monitor 主线程扫盘卡顿；
   - **下载中与健康流水**：新增 `VFSDownloadStateSnapshot`（活跃批次进度/暂停态/总速率、在途单包进度、共享消费者数、Range 206 / Stream 200 模式，覆盖运行期下载与 `WeakOnline` 启动更新）与固定容量环形缓冲 `VFSDiagnosticEvent`（记录初始化、失败、坏包回退、误克隆自愈、空闲回收等关键内部事件）。
4. **深色现代 DevTools 风格 IMGUI 面板**：
   - 纯代码 9-slice 圆角自绘纹理（关闭态自动 `Destroy` 零残留），采用深灰蓝配色、顶部紧凑状态胶囊（含错误提示与精确宽度测量）、等宽三联 KPI 概览卡（内存 / 磁盘分段进度条 / 下载）+ 彩色状态胶囊 + 斑马纹列表与大表分页上限，重组为 `Packages` / `Handles & Assets` / `Disk` / `Downloads` / `Scenes & Log` 五页签。

### 8.2 待定增强项（Backlog，暂不实施）
1. **非 Prefab 句柄生命周期自动托管绑定（待定）**：
   - 参考 UniTask / R3 的 `.AddTo(this)` 习惯，为 `AssetHandle` / `SubAssetsHandle` / `RawAssetHandle` 等提供绑定至宿主 `GameObject` / `Component` 的自动释放扩展（`OnDestroy` 批量 `Release`），以及面向非 `MonoBehaviour` 控制器/状态机的 `VFSAssetScope` 作用域容器，进一步降低业务漏释风险。
2. **契约细节与一致性打磨（待定）**：
   - **`ToUniTask(ct)` 静默取消语义显式说明**：明确标注令牌取消时返回 `Status == Canceled` 句柄而非抛出 `OperationCanceledException`（与原生 UniTask 习惯的差异提示）。
   - **`CreateDownload` 路径缺失策略评估**：当前 `CreateDownload` 找不到路径/引用时抛出 `KeyNotFoundException`，而 `Load*` 全系返回 `Failed` 句柄；后续可评估是否保持抛异常并在 XML 注释显式声明，或统一返回 `Failed` 态 `VFSDownloadHandle`。
   - **`Contains(VFSAssetReference)` 基类多态一致性**：当泛型 `VFSAssetReference<T>` 向上转型为基类 `VFSAssetReference` 调用 `Contains` 且目标资产为 `RawOnly` 时，按 `ReferenceKind` 统一判定以避免基类与泛型重载返回结果差异。
3. **极端并发与热更边界加固（低频待定）**：
   - **`WeakOnline` 更新确认弹窗取消协同**：若业务在 `onWeakOnlineUpdateAsync` 回调内先等待独立 UI 确认而尚未等待下载句柄，外部 `Shutdown()` 无法直接中断该 UI 等待；后续可评估透传初始化 `CancellationToken`。
   - **清空缓存与并发读/快速重启协调**：`ClearAllCacheAsync()` 在后台线程按起始保护名单删包，若期间并发新加载未缓存的纯持久化 Raw 或不等清理完成即 `Shutdown` + 重启，存在删除竞态（当前由业务约定在静默清理界面等待完成）。
   - **`Online` 预下载同长度坏包识别**：`CreateDownload` / `IsLocallyReady` 当前按文件存在与长度快判，无随包副本的同长度损坏持久化包不会进入预下载；后续可按需对未命中认证缓存的候选包补异步校验。
   - **下载批次内部注销与业务回调隔离**：将 `VFSDownloadManager` 的活跃批次内部注销独立于公开 `VFSDownloadHandle.Completed` 事件，避免首个业务订阅者抛异常跳过后续订阅与内部注销。
