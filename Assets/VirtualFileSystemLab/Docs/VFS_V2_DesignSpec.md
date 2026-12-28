# VirtualFileSystem V2 架构设计规格书

> **框架定位**：面向 Unity 2022.3 LTS（C# 9.0）的轻量、低侵入虚拟文件系统与资源热更框架。  
> **目标平台**：Windows PC 主力运行；已预置跨平台抽象与防护（`VFSPlatform`、异步随包清单读取、流式写盘、WebGL 同步入口拦截）。  
> **工程隔离**：`Assets/VirtualFileSystem/` 为 100% 纯净可导出包（零测试代码、零测试夹具）；验证工程、夹具资产与自动化回归均隔离于 `Assets/VirtualFileSystemLab/`。  
> **命名空间与程序集**：`Nova.VFS`（`Nova.VirtualFileSystem`） / `Nova.VFS.Editor`（`Nova.VirtualFileSystem.Editor`）。

---

## 1. 核心架构与设计原则

1. **配置极简、加载无感**：资产只需组织在虚拟目录树内，依赖分析、场景隔离、Raw 识别、自动分包与 SBP 构建全部自动完成；业务层通过静态 API（`VirtualFileSystem`）或 Inspector 弱引用（`VFSAssetReference<T>`）加载，无需感知 AssetBundle。
2. **全链路结构统一、产物与模式解耦**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用 **100% 同一套目录结构**；同一份产物可在启动时自由切换 `Standalone`（纯离线）、`WeakOnline`（弱联网）或 `Online`（强联网）。
3. **现代异步内核**：基于 `UniTask` + `CancellationToken` + `VFSSharedAsyncGate` 多等待者扇出，彻底消除碎片化状态机与同步阻塞风险。
4. **控制权归属业务**：应用版本与资源版本号由业务自主决定；初始化与热更绝不擅自删除本地旧包；所有加载错误默认静默返回 `Failed` 句柄（按需开启日志）。

```mermaid
flowchart TD
    Biz["业务层调用"] --> Facade["VirtualFileSystem 静态入口"]
    Biz --> Ref["VFSAssetReference / SceneRef / RawRef (GUID)"]
    Ref --> Facade

    Facade --> Backend{"运行后端"}
    Backend -->|"Editor 模拟"| EdBack["EditorAssetDatabaseBackend"]
    Backend -->|"Player / Editor 真实 AB"| RtBack["RuntimeBundleBackend"]

    RtBack --> Init["VFSInitializer (Standalone / WeakOnline / Online)"]
    RtBack --> ResMgr["VFSResourceManager (资产缓存 / VFSPackageStore / VFSSceneLoader)"]
    RtBack --> DlMgr["VFSDownloadManager (策略 X 消费者计数 / 暂停恢复)"]

    Init --> Manifest["VFSManifest (v1 二进制清单 + 双表 O1 索引)"]
    Init --> Storage["IFileStorage / WindowsFileStorage (AssetFiles > StreamingAssets, 校验缓存)"]
    Init --> Remote["IRemoteFileSource / HttpRemoteFileSource (Range 206 / 流式 200)"]

    ResMgr --> Storage
    ResMgr --> DlMgr
    ResMgr --> Monitor["VFSRuntimeMonitor (游戏内 IMGUI + F9)"]
    DlMgr --> Remote
    DlMgr --> Storage
```

---

## 2. 编辑器工具与资产配置现状

顶部菜单 `VFS/` 仅提供 1 个正式入口 `VFS/虚拟文件系统`（另在 Lab 中提供 1 个开发验收入口 `VFS/构建真机验证 Player`）：

### 2.1 资源浏览窗口（`VFSBrowser`，菜单 `VFS/虚拟文件系统`）
- **纯粹的目录树配置视图**：顶部工具栏为新建磁盘（`+`）、搜索框与右侧 **Editor 后端切换图标**（`d_SignalReceiver Icon`，默认 `AssetDatabase` 模拟，点击橙色高亮切换为真实 AB / 远端，状态按项目路径存于 `EditorPrefs`，不污染 SVN）以及 **构建与分析窗口入口按钮**（`overlays/toolstoggle`，点击打开 `VFSAnalysisWindow`）。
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
- **弱引用类型**：`VFSAssetReference<T>`、`VFSAssetReference`、`VFSSceneReference`、`VFSRawReference`。仅序列化 `Asset GUID + 可选 subAssetName`，不产生硬引用；相等性比较包含引用种类（`Asset` / `Scene` / `RawFile`），同 GUID 混合集合互不碰撞；自定义绘制器在右侧 Picker 圆点处垫淡绿色底色以与原生强引用区分，数组/`List` 元素省略无意义的 GUID 标签并铺满整行，内置 VFS 目录树选择窗（`VFSAssetPickerWindow`），支持主/子资产拖拽与未入库资产下拉选择已有虚拟磁盘加入（同盘子树已有该 GUID 时自动就地升级 `AssetAndRaw`）。
- **首包强引用告警（`VFSReferenceAuditUtility`）**：分析与构建时扫描 `EditorBuildSettings.scenes`（启用场景）与 `Assets/**/Resources/` 依赖链，发现强引用 VFS 资产时明确告警并支持定位，不做隐式改写。

### 2.3 构建与分析窗口（`VFSAnalysisWindow`，由 `VFSBrowser` 工具栏按钮打开）
- **Tab 0「构建与部署」（`VFSBuildDeployPanel`）**：
  1. **构建配置**：快捷同步编辑 `应用版本 (AppVersion)`（即 `PlayerSettings.bundleVersion`）、手动输入 `资源版本 (ResVersion)`（实时校验格式与防覆盖拦截）、并列提供 **「试算分析（HH:mm:ss）」** 与 **「一键构建资源包」**。
  2. **差量导出**：恒定高度区域，按 **`应用`** → **`基准` → `目标`** 实时预览变更包数与体积，点击 **`差量导出 ▾`** 导出文件夹或 `.zip`（不足 2 个版本或基准与目标相同时自动置灰）。
  3. **历史版本**：自适应撑满剩余高度，跨全部应用版本列出全部历史构建（支持点击全部 5 列表头自然排序，各应用版本最新行最左侧带绿点标识）；行内提供 **`全量导出 ▾`**（文件夹 / `.zip` / 覆盖到 `StreamingAssets` 目录，跨应用版本覆盖带拦截警告）与 **`删除版本`**（删除清单前预估并采用 Fail-Closed 策略自动回收孤儿 `.pkg` 与空目录：若任一留存版本清单缺失或不可读，则阻断物理删包以防误删）。
  4. **底部随包状态条**：实时展示当前 `StreamingAssets/Nova/{Platform}/` 状态（空 / 完整 / 部分随包 / 异常 / 应用版本不匹配告警），附 **`清空随包`** 与 **`打开`** 按钮。
- **Tab 1「依赖与分包分析」（`VFSAnalysisPanel`）**：
  - 尚无分析结果前页签自动置灰；试算或正式构建后自动激活并同步结果；
  - 提供 KPI 摘要条、并排等高的「包分类构成（点击联动筛选）」与「包体积分布（4 色堆叠柱状图：显式 / 共享 / 场景 / Raw，悬停展示明细）」卡片、强引用告警面板，以及上下可拖动的排序包表与资产/依赖/被依赖三子页签详情检视器（包含资产/内联列表支持体积/路径/类型多维排序与按资产类型体积占比芯片筛选，依赖/被依赖列表支持体积/名称/分组排序，列表均采用视口裁剪虚拟滚动）。

---

## 3. 自动分包算法与定稿依据

分包器 `VFSBundleGrouper` 基于独立 UPM 包 `com.unity.scriptablebuildpipeline`（不引入 Addressables），原生划分三类一等包：**`AssetBundle` / `SceneBundle` / `RawFile`**。

### 3.1 分包规则（默认常量：`2MB / 512KB / 8桶`，支持 `VFSBuildPipeline.SetGroupingOptions` 调整）
1. **RawFile**：强制 `1 文件 = 1 RawFile`，稳定命名 `raw_<guid>`（`AssetAndRaw` 模式同时参与正常 AB / `MergeBundle` 分包）。
2. **Scene（`.unity`）**：强制 `1 场景 = 1 SceneBundle`，绝不与普通资产混包。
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
   - 构建前执行 **Bundle 级 DAG 拓扑环检测与自动破环**（保护常驻包与 SCC 原子单元不拆，按确定性顺序优先拆出引发回边且体积最大的肇事单元，结束后强制校验终态严格无环，发现残环立即阻断构建）；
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
- **可追溯构建报告**：每次构建在 `Manifest/<ResVersion>/vfs_manifest_report.xml`（UTF-8 编码）头部记录 `AppVersion`、`ResVersion`、`BuildTime="yyyyMMdd-HHmmss"` 与构建机器码 `BuildMachineId`（不写入运行时 `.bin`，保障跨机二进制哈希确定性）；历史列表优先解析 XML 报告时间，缺失时兜底使用 `.bin` 修改时间。

### 4.2 全链路统一目录结构
`VFSEditorPaths` 显式按 `VFSPlatform`（由 `BuildTarget` 映射）解析各平台输出与缓存路径。SBP 中间缓存隔离于 `VFSBuild/_BundleCache/{Platform}/`；**构建仓库（`VFSBuild/{Platform}/{AppVersion}/`）、远端 HTTP、随包目录（`StreamingAssets/Nova/{Platform}/`）、持久化目录（`<AppRoot>/AssetFiles/`）与导出包均采用同一套结构**：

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

- **全链路同构定稿依据**：消除「离线包 vs 远端包」格式割裂；热更提交先写 `Manifest/<ResVersion>/` 再单文件原子替换 `version.txt` 杜绝半写损坏；Windows 客户端直接覆盖差量补丁到 `AssetFiles/` 后旧清单仍在，修改 `version.txt` 即可秒级回退或前进。
- **双目录联合读原则**：运行期始终采用 `AssetFiles 优先 + StreamingAssets 兜底` 联合读取（支持随包目录仅带部分首包资源或完全为空），绝不做首启全量拷贝，避免双倍磁盘空间与首启卡顿。

---

## 5. 对外公开 API 与运行时机制

### 5.1 核心 API 契约（`VirtualFileSystem`）
- **同步与异步句柄分离**：同步句柄无 `GetAwaiter`（编译期杜绝误 `await`）；池化状态 + `generation` 令牌防重复释放或悬空访问；除场景外均实现 `IDisposable` + `Release()`。
- **初始化与查询**：
  - `InitAsync(VFSInitOptions, CancellationToken)`（离线模式同样走异步初始化以统一启动契约）：支持 `PlayMode`、`RemoteFileSource`、`OnWeakOnlineUpdateAsync`、`LogLoadErrors`（默认 `false`）、`EnableRuntimeMonitor`（默认 `false`）+ `MonitorToggleKey`（默认 `F9`）、`AutoLoadResidentShaders`（默认 `true`，`vfs_monoscripts` 始终预加载）、`WarmUpShaderVariants`（默认 `true`）、`IdleUnloadDelaySeconds`、`MaxConcurrentDownloads`（默认 `4`）。
  - `PreloadResidentShadersAsync(...)`、`Shutdown()`、`Contains(...)`、`IsLocallyReady(...)`、`GetAssetPaths(prefix, recursive)`。
- **资产与子资产**：同步与异步成对提供 `LoadAsset<T>` / `LoadAsset`、`LoadSubAsset<T>`、`LoadAllSubAssets<T>`；运行时内部划分为 `VFSPackageStore`（包级生命周期）、`VFSSceneLoader`（场景生命周期）与 `VFSResourceManager`（资产缓存与统一共享异步管线），支持同帧同步接管在途异步 `AssetBundleCreateRequest`、多依赖加载中途临时钉住已加载包防误卸载、多消费者共享实时 `Progress` 与独立取消，以及 `CancellationTokenSource` 唯一所有权自动释放；同步加载仅读本地已就绪资源（持久化坏包自动回退随包副本），远端未就绪直接返回 `Failed` 不阻塞主线程。
- **预制体双路径实例化**：
  - **路径 1（手动）**：`LoadAsset<GameObject>` + 原生 `Object.Instantiate` + 手动 `Release()`（适合对象池模板）。
  - **路径 2（托管）**：`Instantiate` / `InstantiateAsync`（支持在途取消不产生孤儿物体）+ 直接 `Object.Destroy(go)` 或 `ReleaseInstance(go)` 自动归还引用计数；`VFSInstanceReleaser` 对**激活态**误用原生 `Object.Instantiate(go)` 克隆出的物体在 `Awake()` 自动补领独立引用租约并输出 `Debug.LogWarning`。
- **Raw 原始文件**：`LoadRawFile` / `LoadRawFileAsync` 仅定位路径与锁定引用（不主动读入内存）；句柄统一提供 `FilePath`、`ReadAllBytes(cacheInMemory)`、`ReadAllText(encoding, cacheInMemory)`、`OpenRead()`、`CacheBytes()`。
- **场景加载**：`LoadScene` / `LoadSceneAsync`（提供对标原生的 `AllowSceneActivation`、`Progress`、`Scene`、`Cancel()`；依赖阶段取消直接中止，进入 Unity 原生阶段后 `Additive` 放行并自动卸载，`Single` 受引擎约束放行激活以解锁异步场景队列、句柄置 `Canceled` 但无法阻止该场景激活）；场景释放完全由 `SceneManager.sceneUnloaded` 按精确 `Scene` 实例自动回收计数，不提供手动 `Release()`。
- **下载、内存与缓存运维**：
  - 预下载：`CreateDownload(...)` / `CreateDownloadByPrefix(...)` / `CreateDownloadAll()` → `VFSDownloadHandle`（支持 `Start()` 前读 `TotalBytes` / `PendingPackageCount`，运行期 `Pause()` / `Resume()` / `Cancel()` / `Progress` / `SpeedBytesPerSecond`；速率自动扣除暂停时长并在完成后冻结，并发失败时安全等待所有 Worker 退出后再释放 CTS）。
  - 内存回收：引用归零不立即销毁；按需调用 `UnloadUnusedAsync(unloadUnityUnusedAssets)`（不强制 `GC.Collect()`）；配置 `IdleUnloadDelaySeconds > 0` 时由框架内置轻量异步轮询自动回收零引用包（轮询间隔自适应 `[0.1s, 5.0s]`，零回收项时零 GC，同时保留 `TickIdleUnload` 手动触发入口）。
  - 磁盘缓存运维：`GetPersistentCacheSizeBytes()`、`ClearUnusedCacheAsync()`（清理非当前清单及同 `AppVersion` 离线 `version.txt` 指针引用的 `.pkg`、残留 `.download` 与过期 `Manifest/<oldVer>/`，跳过锁定及在途下载包；离线清单不可读时采用 Fail-Closed 策略中止清理，跨 `AppVersion` 失效旧版正常回收）、`ClearAllCacheAsync()`（保护锁定与在途下载包）。
  - 运行时诊断：`CaptureDiagnosticsSnapshot()` + 游戏内零常驻开销 `VFSRuntimeMonitor`（`F9` 唤起）。

### 5.2 三模式边界、不自动删旧包与下载暂停策略
- **`Standalone`（纯离线）**：不联网；优先 `AssetFiles` 完整清单，应用版本不匹配/损坏/缺包时安全回退随包清单，绝不删除持久化文件；本地文件采用 `verified_packages.txt`（记录 `FileName|Size|LastWriteTimeUtcTicks`，原子批量落盘）做快检，未认证或时间戳变动时执行 MD5 校验，坏包自动失效认证并尝试回退随包副本。
- **`WeakOnline`（弱联网 = 启动全量热更 + 运行期纯离线）**：启动于内存校验远端清单，对未命中认证缓存的持久化包并发执行异步 MD5 校验（坏包即删并纳入待下载列表），通过 `OnWeakOnlineUpdateAsync` 交业务控制进度/暂停/跳过；全部新包校验落盘后才原子切换 `version.txt`；任何失败/断网/跳过均安全回退本地完整旧版（`IsFallbackOffline == true`）并保留 `.download` 断点；进入运行期后禁止网络下载。
- **`Online`（强联网 = 强一致 + 边玩边下）**：启动必须连上远端协商最新清单（失败不降级），仅按版本号缓存 `Manifest/<remoteVersion>/` 而不覆写离线 `version.txt` 指针，保障随时断网切 `WeakOnline` / `Standalone` 仍可回退磁盘既有完整版本；运行期支持预下载与异步边玩边下。
- **全模式不默认自动清理旧包（定稿依据）**：同一应用版本可能以不同模式混切启动；若联网初始化默认清理旧包，会破坏离线多版本秒级回退能力。所有旧包与旧清单清理统一交由业务主动调用 `VirtualFileSystem.ClearUnusedCacheAsync()` 掌控。
- **自适应下载暂停（方案 B → 方案 A）与策略 X**：
  - 默认 **方案 B（HTTP 206 Range）**：分块写 `.download`，暂停立即中止请求并保留已落盘断点；Range 分块探测采用带硬字节上限的 `BoundedRangeDownloadHandler`，遇非 Range 服务端返回 HTTP `200` 且超出单块长度时在响应头/首片即刻中止，防止大包吃进内存导致 OOM；
  - 探测到服务端返回 HTTP `200` 自动降级 **方案 A**：改用 `DownloadHandlerFile` 流式写盘（恒定低内存防 OOM），暂停立即中止并丢弃未完成临时文件，恢复从 0 重下；
  - **策略 X（统一消费者计数）**：`VFSDownloadHandle` 与 `LoadAssetAsync` 均为同等上游消费者，单上游取消仅结束自身句柄，**仅当全部上游消费者归 0 时才真正中止底层 HTTP 请求**。

---

## 6. 工程目录与自动化验证体系

```text
Assets/VirtualFileSystem/                       # 100% 纯净可导出框架（零测试/零夹具）
├── Runtime/                                    # Nova.VirtualFileSystem（28 文件）
│   ├── Core/                                   # VirtualFileSystem、VFSInitializer、VFSInitOptions、VFSVersion、Enum
│   ├── Diagnostics/                            # VFSRuntimeMonitor
│   ├── Handles/                                # AssetHandles、HandleState、VFSAssetReference、VFSInstanceReleaser
│   ├── Loader/                                 # IVFSBackend、RuntimeBundleBackend、VFSResourceManager、VFSPackageStore、VFSSceneLoader、VFSDiagnosticsSnapshot
│   ├── Manifest/                               # VFSManifest、VFSPackageInfo
│   ├── Remote/                                 # IRemoteFileSource、HttpRemoteFileSource、VFSDownloadManager、VFSDownloadHandle
│   ├── Storage/                                # VFSPaths、IFileStorage、WindowsFileStorage
│   └── Utility/                                # VFSSharedAsyncGate、VFSUtility
└── Editor/                                     # Nova.VirtualFileSystem.Editor（20 文件）
    ├── Backend/                                # EditorAssetDatabaseBackend、VFSEditorBootstrap
    ├── Browser/                                # VFSBrowser、VFSTreeView、VFSAnalysisWindow、VFSAnalysisPanel、VFSBuildDeployPanel
    ├── Build/                                  # DependencyGraphBuilder、VFSBundleGrouper、VFSGroupingModels、VFSBuildPipeline、VFSDeploymentUtility、VFSReferenceAuditUtility
    ├── Config/                                 # VFSEditorPaths、VFSEditorSettings、VFSDiskStore、VFSTreeNode、VFSAssetSyncPostprocessor
    └── Inspector/                              # VFSAssetReferenceDrawer、VFSAssetPickerWindow

Assets/VirtualFileSystemLab/                    # 验证工程与回归套件（不随正式包导出）
├── Docs/                                       # 本设计规格书（VFS_V2_DesignSpec.md）
├── Content/                                    # 12 组固定实景测试资产
├── VFS_TestBoot.unity                          # 独立真机验证专用场景（Editor 播放直接提示跳过）
├── Scripts/                                    # Nova.VirtualFileSystem.TestFixtures（VFSValidationCases、VFSTestBoot）
├── Editor/                                     # Nova.VirtualFileSystem.TestFixtures.Editor（VFSPlayerValidationBuild）
└── Tests/
    ├── EditMode/                               # Nova.VirtualFileSystem.Tests.EditMode（37 条用例 + VFSPlayModeBuildSetup）
    └── PlayMode/                               # Nova.VirtualFileSystem.Tests.PlayMode（49 条用例）
```

### 三层回归防线
1. **离线编译与契约门禁（`Tools/Test-VFSSource.ps1`）**：校验全部 6 个程序集 + Player 条件编译 0 错误，以及 7/7 公开 API 与句柄编译期契约。
2. **EditMode（37 条）**：覆盖确定性二进制清单与双表索引、`AppVersion`/`ResVersion` 校验与 UTF-8 XML 报告、`VFSAssetReference` 种类相等性、扁平 XML 与 `ReferenceFolder` 增量相关性过滤、重名检测、分包精准边界/SCC 原子破环与终态 DAG 门禁/顺序无关性、`VFSBuildPipeline.SetGroupingOptions`、`VFSEditorPaths` 显式平台映射、12 组实景资产分析与强引用审计、隔离 SBP 构建与 `link.xml` 幂等同步、历史归档防覆盖、统一导出及删除版本 Fail-Closed 孤儿包清理。
3. **PlayMode（49 条）+ 独立真机 `.exe` Player（9/9，共享 `VFSValidationCases`）**：覆盖全公开 API（含双表 `Asset+Raw`、子资产、托管实例化与自愈、多依赖加载中途防卸载、并发同步/异步状态守卫、多消费者共享进度与独立取消、`IdleUnloadDelaySeconds` 内置自动驱动、`Single`/`Additive` 场景挂起取消及 `Shutdown` 交错句柄终态防挂起与自动回收）、真实本地 `HttpListener` 的 HTTP 206/200 大包流式降级、策略 X 消费者计数、暂停时长扣减速率、同步抛错/临时目录失败/失败回调立即重试去重（资产层与独立下载层）/暂停秒恢复/暂停态 `Shutdown` 唤醒与回调异常隔离/并发失败安全收尾、三模式回退与 `Online` 不覆写离线指针、`Online` 清理缓存保留同 `AppVersion` 离线版本及跨 `AppVersion`（含同 `ResVersion`）回收、在途下载保护与清理门闩、`WeakOnline` 只读/可写同长度损坏包拦截修复、指针原子替换失败保旧指针、`WeakOnline` 暂停回调中途 `Shutdown` 解锁、同步/异步坏包回退随包、不默认清旧包与显式 `ClearUnusedCacheAsync()` 清理。真机 `.exe` 额外支持 `--vfs-quit` 自动化 CLI 报告输出。

---

## 7. 关键使用边界与工程备忘

> [!IMPORTANT]
> **未激活态原生克隆边界（用户文档必写）**：对处于未激活态（`activeInHierarchy == false`）的 VFS 托管实例执行 Unity 原生 `Object.Instantiate` 时，克隆体不会当场触发 `Awake()` 补领引用；若原体被销毁且触发 `UnloadUnusedAsync()` 卸掉 AB 后再激活克隆体，克隆体将丢失资源依赖。对象池或需克隆场景应使用路径 1 持有模板，或统一调用 `VirtualFileSystem.Instantiate`。

### 7.1 跨平台按需接入备忘（已预置抽象，暂不留空壳代码）
- **Android**：Gradle 配置 `aaptOptions { noCompress ".pkg" }` 防止 APK 二次压缩；实现 `AndroidFileStorage`（`UnityWebRequest` 读取 `StreamingAssets` 中的 `version.txt` 与清单；随包 `RawFile` 首次按需解压至 `Application.persistentDataPath`）。
- **iOS**：持久化目录切至 `Application.persistentDataPath`，并对缓存根目录调用 `UnityEngine.iOS.Device.SetNoBackupFlag` 防止 iCloud 备份拒审。
- **macOS / Linux**：持久化目录切至 `Application.persistentDataPath`。
- **WebGL**：已拦截全部同步加载入口抛出 `NotSupportedException`；后续按浏览器缓存与 `UnityWebRequestAssetBundle` 单独实现存储与加载后端。

### 7.2 编辑器操作深度自动化备忘（暂不实施）
- 真实鼠标拖拽、键盘焦点与 IMGUI 视觉外观不纳入自动化承诺；若后续大幅重构 `VFSTreeView` 交互或 `VFSAssetSyncPostprocessor`，可再按需抽取轻量 `VFSTreeController` 统一 `CommitChange() -> VFSDiskStore.SaveAll()` 并补沙盒同步用例。

---

## 8. 后续计划与待定增强项

### 8.1 已落地补充（代码审查与 API 友好度第一批）
- **真实 AB 后端 `Component` 加载一致性**：`VFSResourceManager` 同步/异步加载当目标类型为 `Component` 时自动按 `GameObject` 加载并取根组件，与 Editor 模拟后端及 `VFSAssetReference<TComponent>` 保持 100% 一致。
- **异步失败零泄漏与子资产零 GC**：异步加载失败时先归还临时依赖包与消费者 `RefCount` 再标记 `Failed`，杜绝业务漏调 `Release()` 导致包常驻；`SubAssetsHandle<T>.Assets` / `AsyncSubAssetsHandle<T>.Assets` 底层直接构造真实类型 `T[]`，多次读取零重新分配。
- **API 友好度增强**：新增 `Instantiate<T>` / `InstantiateAsync<T>`（配套 `AsyncInstantiateHandle<T>` 与 `ReleaseInstance(Component)`）、`LoadAllSubAssets<T>(VFSAssetReference)` / `CreateDownload(VFSAssetReference)` 对称重载，以及 `VFSAssetReferenceExtensions` 便捷扩展方法（支持 `ref.LoadAsset()`、`ref.Instantiate()`、`sceneRef.LoadSceneAsync()`、`rawRef.LoadRawFileAsync()` 等）。
- **分包与分析体积口径切换为 `Library/Artifacts/` 导入产物**：`DependencyGraphBuilder` 对经 Importer 转码的资产（贴图、模型、音频、Shader 等）改为优先读取当前激活平台在 `Library/Artifacts/` 下的导入产物总大小（缺失时自动回退源文件大小）；`RawFile` 与 `.unity`/`.prefab`/`.mat`/`.asset` 等原生序列化资产仍取 `Assets/` 文件大小；分包阈值沿用原有配置参数，分析页文案统一为「预估体积」；在 `README.md` 中约定试算与构建前先切换至目标构建平台。

### 8.2 待定增强项（Backlog，暂不实施）
1. **非 Prefab 句柄生命周期自动托管绑定（待定）**：
   - 参考 UniTask / R3 的 `.AddTo(this)` 习惯，为 `AssetHandle` / `SubAssetsHandle` / `RawAssetHandle` 等提供绑定至宿主 `GameObject` / `Component` 的自动释放扩展（`OnDestroy` 批量 `Release`），以及面向非 `MonoBehaviour` 控制器/状态机的 `VFSAssetScope` 作用域容器，进一步降低业务漏释风险。
2. **契约细节与一致性打磨（待定）**：
   - **`ToUniTask(ct)` 静默取消语义显式说明**：明确标注令牌取消时返回 `Status == Canceled` 句柄而非抛出 `OperationCanceledException`（与原生 UniTask 习惯的差异提示）。
   - **`CreateDownload` 路径缺失策略评估**：当前 `CreateDownload` 找不到路径/引用时抛出 `KeyNotFoundException`，而 `Load*` 全系返回 `Failed` 句柄；后续可评估是否保持抛异常并在 XML 注释显式声明，或统一返回 `Failed` 态 `VFSDownloadHandle`。
   - **`Contains(VFSAssetReference)` 基类多态一致性**：当泛型 `VFSAssetReference<T>` 向上转型为基类 `VFSAssetReference` 调用 `Contains` 且目标资产为 `RawOnly` 时，按 `ReferenceKind` 统一判定以避免基类与泛型重载返回结果差异。
3. **首包随包裁剪（按需）**：在 `VFSDeploymentUtility` 与覆盖随包流程中支持按磁盘或路径前缀筛选仅拷贝首包所需 `.pkg`（保留完整清单），满足联网模式轻首包发版需求。
4. **多平台存储与构建适配**：按第 7.1 节备忘逐步补齐 Android / iOS / macOS / Linux / WebGL 适配层与对应真机验证。
