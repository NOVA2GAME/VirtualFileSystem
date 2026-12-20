<div align="center">

<img src="docs/media/banner.png" alt="Nova VirtualFileSystem Banner" width="100%" />

<br />

![Unity](https://img.shields.io/badge/Unity-2022.3%2B-000000?style=flat-square&logo=unity&logoColor=white)
![UPM](https://img.shields.io/badge/UPM-v1.1.2-16A34A?style=flat-square)
![SBP](https://img.shields.io/badge/Build-SBP%201.21.23-2563EB?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%20PC-7C3AED?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-F59E0B?style=flat-square)

**面向 Unity 的轻量级虚拟文件系统与资源热更框架**
<br />
以虚拟目录树与 GUID 弱引用屏蔽 AssetBundle 复杂度；内置自动依赖分包、SBP 增量构建、全链路同构版本管理、离线 / 弱联网 / 强联网三模式运行、自适应断点续传与游戏内 `F9` 监控面板。

<p>
  <a href="#效果预览">效果预览</a> ·
  <a href="#核心特性">核心特性</a> ·
  <a href="#环境与依赖要求">环境要求</a> ·
  <a href="#安装方式upm-via-git">UPM 安装</a> ·
  <a href="#快速开始三步接入">快速开始</a> ·
  <a href="#编辑器工作流">编辑器工具</a> ·
  <a href="#运行模式与统一目录结构">运行模式与目录</a> ·
  <a href="#常用代码-api-速查">代码 API</a> ·
  <a href="#windows-部署与服务端清单">部署清单</a> ·
  <a href="#已知边界与注意事项">已知边界</a>
</p>

</div>

---

## 效果预览

<table>
  <tr>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/browser-config.png" alt="VFS 虚拟目录树配置窗口" width="100%" />
      <br />
      <sub><strong>虚拟目录树配置</strong>：多盘管理、物理引用目录、合包、三态 RawMode 与子资产展开</sub>
    </td>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/build-deploy.png" alt="VFS 构建与部署工作台" width="100%" />
      <br />
      <sub><strong>构建与部署工作台</strong>：自主版本管理、差量导出、多应用历史排序与随包状态监控</sub>
    </td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/analysis-panel.png" alt="VFS 依赖与分包分析面板" width="100%" />
      <br />
      <sub><strong>依赖与分包分析</strong>：分类筛选、4 色堆叠体积分布、强引用审计与上下游依赖跳转</sub>
    </td>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/runtime-monitor.png" alt="游戏内 F9 运行时监控面板" width="100%" />
      <br />
      <sub><strong>游戏内 F9 运行时监控</strong>：真机零常驻开销，实时查包引用计数、依赖与缓存占用</sub>
    </td>
  </tr>
</table>

---

## 核心特性

- **傻瓜式虚拟目录树配置**：通过 `VFSBrowser` 拖拽资产或挂载物理目录（自动同步增删改移），每个虚拟磁盘独立保存为极简扁平 XML（仅存 `Guid`），支持多路径映射同一资产（零冗余打包）、子资产展开预览与单文件三态 `RawMode`（`Asset` / `RawOnly` / `Asset + Raw`）。
- **零配置自动分包与依赖分析**：基于 `Scriptable Build Pipeline (SBP)` 自动区分 `AssetBundle` / `SceneBundle` / `RawFile`；默认 `2MB` 共享大包独立、`512KB` 纯叶子 8 桶确定性哈希（支持通过 `VFSBuildPipeline.SetGroupingOptions` 调整参数）、Tarjan 资产真环合并、SCC 原子级 Bundle 破环与终态 DAG 强校验、内置/自定义 Shader 与 MonoScript 常驻分离、SBP `link.xml` 自动同步至 `Assets/VFS/Generated/link.xml`，以及首包强引用审计。
- **全链路同构的业务自主版本控制**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用 **100% 同一套目录结构**（`version.txt + Manifest/<ResVersion>/ + Packages/*.pkg`）；支持跨全应用版本历史排序、全量/差量文件夹与 `.zip` 导出、删除版本 Fail-Closed 孤儿 `.pkg` 回收，以及修改 `version.txt` 秒级前进/回退。
- **一份产物，三种运行模式自由切换**：启动时通过 `VFSInitOptions` 自由选择 `Standalone`（纯离线）、`WeakOnline`（启动全量热更与完整性校验 + 运行期离线）或 `Online`（强一致 + 预下载 / 边玩边下，不覆写离线 `version.txt` 指针）；初始化绝不擅自删除本地旧包，清理时机完全交由业务掌控。
- **现代异步 API 与自适应断点续传**：基于 `UniTask` 实现同步/异步句柄编译期彻底分离、同帧同步接管在途异步加载、预制体手动/托管双路径（激活态原生误克隆自愈并输出告警）、原生 `AllowSceneActivation` 场景加载与 `sceneUnloaded` 自动回收、空闲零引用包内置自动卸载（`IdleUnloadDelaySeconds`）；HTTP 下载默认 206 Range 分块续传，遇非 Range 服务端 `200` 大包即刻中止内存探测并降级低内存流式写盘，具备策略 X 跨上游共享包保护、暂停时长扣减速率与 Windows 杀毒软件短暂锁文件重试。
- **双后端调试与游戏内零开销监控**：编辑器内一键切换 `AssetDatabase` 模拟与真实 AB/远端后端；内置纯 IMGUI 的游戏内 `VFSRuntimeMonitor`（`F9` 唤起，隐藏态零 `OnGUI` 开销）。

---

## 整体架构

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

## 环境与依赖要求

| 项目 | 要求 / 验证基准 |
| --- | --- |
| Unity 版本 | `2022.3 LTS`（验证基准：`2022.3.53f1c1`，C# 9.0） |
| 必需依赖 — SBP | `com.unity.scriptablebuildpipeline` `1.21.23`（UPM 自动安装） |
| 必需依赖 — UniTask | [Cysharp/UniTask](https://github.com/Cysharp/UniTask)（需先在目标工程中安装，程序集名为 `UniTask`） |
| 当前支持平台 | **Windows PC**（已预置 `VFSPlatform` 与异步存储接口，其他平台待按需扩展） |

---

## 安装方式（UPM via Git）

本仓库以整个开发工程为根目录，纯净插件包位于子目录 `Assets/VirtualFileSystem`，通过 UPM `?path=` 参数按包安装，**不会**将仓库内的测试夹具与验证工程（`Assets/VirtualFileSystemLab`）引入业务项目。

### 前置步骤：安装 UniTask

若目标工程尚未安装 `UniTask`，可先通过 Package Manager 的 `Add package from git URL...` 安装：

```text
https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask
```

### 方式一：通过 Unity Package Manager 界面安装

1. 打开 `Window > Package Manager`。
2. 点击左上角 `+` → `Add package from git URL...`。
3. 输入仓库地址并附带插件子目录路径：

```text
https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem
```

如需锁定特定版本标签、分支或提交，在末尾追加 `#<tag-or-branch>`：

```text
https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.1.2
```

### 方式二：编辑 `Packages/manifest.json`

在目标 Unity 工程的 `Packages/manifest.json` 的 `dependencies` 中添加：

```json
{
  "dependencies": {
    "cn.nova2.vfs": "https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.1.2"
  }
}
```

### 程序集与命名空间

- 业务运行时程序集（`.asmdef`）按需引用 `Nova.VirtualFileSystem`，代码命名空间为 `Nova.VFS`。
- 编辑器扩展程序集按需引用 `Nova.VirtualFileSystem.Editor`，代码命名空间为 `Nova.VFS.Editor`。
- 未划分 `.asmdef` 的默认工程（`Assembly-CSharp`）会自动引用上述程序集。

---

## 快速开始：三步接入

1. **配置资产**：打开顶部菜单 **`VFS > 虚拟文件系统`**，点击左上角 `+` 新建虚拟磁盘（或直接使用默认 `Default` 磁盘），将资产或文件夹拖入目录树，配置会自动保存到 `Assets/VFS/*.xml`。
2. **试算与打包**：打开顶部菜单 **`VFS > 构建与分析`**，在「构建与部署」页确认 `应用版本 (AppVersion)` 并输入本次 `资源版本 (ResVersion)`，点击 **`一键构建资源包`**；构建完成后在下方历史版本行点击 **`全量导出 ▾ > 覆盖到 StreamingAssets 目录`**（纯离线/随包场景）或导出上传至 HTTP 服务器。
3. **启动初始化**：在游戏入口场景中异步初始化 VFS，随后即可按虚拟路径或弱引用加载任意资源。

```csharp
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;

public class GameBoot : MonoBehaviour
{
    private async UniTaskVoid Start()
    {
        await VirtualFileSystem.InitAsync(new VFSInitOptions
        {
            PlayMode = VFSPlayMode.Standalone,
            EnableRuntimeMonitor = true // 调试包开启，按 F9 唤起监控；正式包建议保持默认 false
        });

        // 托管实例化预制体，销毁时直接 Destroy(go) 自动归还引用计数
        GameObject hero = VirtualFileSystem.Instantiate("Game/Hero");
    }
}
```

---

## 编辑器工作流

### 1. 资源浏览窗口（`VFS > 虚拟文件系统`）
- **多盘分文件协同**：每个磁盘对应 `Assets/VFS/{DiskName}.xml`，避免多人协作修改 XML 冲突。
- **物理目录挂载（`ReferenceFolder`）**：将文件夹直接拖入树中会自动建立引用目录并实时同步资产增删改移；右键文件夹可开启 **「合并打包（Merge Bundle）」**（适合散图标/配置集）。
- **细粒度 RawFile（右键 `Raw Mode`）**：
  - `DefaultAsset`（`.bin` / `.db` / `.zip` 等）自动识别为 `RawFile`；
  - Unity 可导入资产（如 `.png` / `.json` / `.bytes`）可单独设为 `Asset`、`Raw Only` 或 **`Asset + Raw`**（同一路径同时支持 `LoadAsset` 和 `LoadRawFile`）。
- **Editor 后端切换**：搜索栏右侧信号图标（`d_SignalReceiver Icon`）默认走 `AssetDatabase` 模拟（零打包开销），点击橙色高亮切换为**真实 AB / 远端后端**，可在 Editor PlayMode 直接联调真实打包产物与热更流程。
- **Inspector 弱引用**：在脚本中声明 `VFSAssetReference<T>`、`VFSSceneReference` 或 `VFSRawReference`，仅序列化 GUID（不产生场景硬引用），点击右侧选择钮直接从 VFS 目录树挑选，未入库资产支持一键加入 `Default` 磁盘。

### 2. 构建与分析窗口（`VFS > 构建与分析`）
- **构建与部署（Tab 0）**：
  - **构建配置**：同步编辑 `应用版本 (AppVersion)`（即 `PlayerSettings.bundleVersion`）、手动指定 `资源版本 (ResVersion)`（防覆盖同名历史版本），并列提供 **`试算分析`**（显示最近分析时间）与 **`一键构建资源包`**。
  - **差量导出**：按 **`应用`** → **`基准` → `目标`** 实时计算变更包数与体积，一键导出差量文件夹或 `.zip`。
  - **历史版本**：展示全应用版本的历史构建（5 列均支持点击表头排序，各应用最新版带绿点标识）；行内提供 **`全量导出 ▾`**（文件夹 / `.zip` / 覆盖到 `StreamingAssets`）与 **`删除版本`**（自动联动回收零引用的孤儿 `.pkg`）。
  - **随包状态条**：窗口底部实时显示 `StreamingAssets/Nova/{Platform}/` 当前存放的版本、包完整度（空 / 完整 / 部分随包 / 应用版本不匹配警告），并提供一键 `清空随包` 与 `打开`。
- **依赖与分包分析（Tab 1）**：
  - 展示总包数、源总体积、共享包统计、**包分类构成**（点击分类行联动筛选）、**包体积分布**（4 色堆叠柱状图：显式 / 共享 / 场景 / Raw，悬停看明细）、**首包强引用冲突告警**，以及可排序多列表格与包内资产 / 上下游依赖一键跳转检视器。

---

## 运行模式与统一目录结构

### 全链路统一目录结构

构建仓库（`VFSBuild/{Platform}/{AppVersion}/`）、远端 HTTP、随包目录（`StreamingAssets/Nova/{Platform}/`）、持久化目录（`<AppRoot>/AssetFiles/`）与导出包均采用同一套结构：

```text
<Root>/
├── version.txt                       # 当前激活的资源版本号指针（单文件原子切换）
├── Manifest/
│   ├── 1.0.0/                        # 多版本清单可并存，互不覆盖
│   │   ├── vfs_manifest.bin
│   │   ├── vfs_manifest.hash
│   │   └── vfs_manifest_report.xml   # 仅构建仓库与导出包携带（含构建时间与机器码）
│   └── 1.0.1/
└── Packages/                         # 按 MD5 命名的共享包池
    └── <PackageName>_<MD5>.pkg
```

> [!TIP]
> **Windows 离线秒级前进 / 回退**：向客户端 `<AppRoot>/AssetFiles/` 覆盖差量补丁时，旧版本的 `Manifest/<oldVer>/` 与 `.pkg` 会完整保留；需要紧急回退时，仅需将 `AssetFiles/version.txt` 改回旧版本号重启客户端即可生效。

### 三种运行模式对比

| 模式 | 启动联网 | 运行期下载 | 断网 / 失败行为 | 适用场景 |
| --- | :---: | :---: | --- | --- |
| `Standalone` | 不联网 | 禁止 | `AssetFiles` 优先；版本不匹配/缺包时安全回退 `StreamingAssets` | 纯单机 / 内网离线 / U 盘拷贝更新 |
| `WeakOnline` | 尝试全量热更 | 禁止（进入后纯离线） | 提交前校验未认证持久化包完整度；断网、报错或用户跳过均安全回退本地完整旧版（`IsFallbackOffline == true`）并保留断点 | 弱网客户端、支持“跳过更新进旧版” |
| `Online` | 必须拉取最新清单 | 允许（预下载 + 边玩边下） | 仅缓存远端清单不覆写离线 `version.txt`；失败直接抛异常，绝不静默降级 | 强一致网游、大包体按需边玩边下 |

> [!NOTE]
> **旧包清理策略**：无论以哪种模式启动，初始化与热更阶段**均不默认自动删除本地旧包与旧清单**（确保同版本多模式混切启动或离线回退不被破坏）。业务可在合适时机主动调用 `await VirtualFileSystem.ClearUnusedCacheAsync()` 回收空间。

---

## 常用代码 API 速查

<details open>
<summary><strong>展开 / 收起：初始化、资产与子资产、预制体、RawFile、场景及热更下载示例</strong></summary>

```csharp
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;
using UnityEngine.SceneManagement;

public class VFSUsageExamples : MonoBehaviour
{
    [SerializeField] private VFSAssetReference<Sprite> iconRef;
    [SerializeField] private VFSSceneReference levelSceneRef;
    [SerializeField] private VFSRawReference configRawRef;

    // 1. 三模式初始化（以 WeakOnline 为例）
    public async UniTask InitWeakOnlineAsync(CancellationToken ct)
    {
        var remote = new HttpRemoteFileSource(
            baseUrl: $"https://cdn.example.com/vfs/{VFSPaths.GetRemoteAppRootRelativePath()}",
            maxConcurrentDownloads: 4);

        await VirtualFileSystem.InitAsync(new VFSInitOptions
        {
            PlayMode = VFSPlayMode.WeakOnline,
            RemoteFileSource = remote,
            LogLoadErrors = true,
            EnableRuntimeMonitor = Debug.isDebugBuild,
            OnWeakOnlineUpdateAsync = async dl =>
            {
                // 启动前展示待下载总量，由业务控制开始、暂停、恢复或跳过（Cancel）
                Debug.Log($"待更新 {dl.PendingPackageCount} 个包，共 {VFSUtility.FormatBytes(dl.TotalBytes)}");
                dl.Start();
                while (!dl.IsDone)
                {
                    // 更新 UI 进度条: dl.Progress / dl.SpeedBytesPerSecond
                    await UniTask.Yield();
                }
            }
        }, ct);
    }

    // 2. 普通资产与子资产（同步 / 异步，均支持 using 自动释放）
    public async UniTask LoadAssetsExampleAsync()
    {
        // 同步加载（仅读本地已就绪资源；失败静默返回 Failed，不阻塞）
        using (AssetHandle<Sprite> handle = VirtualFileSystem.LoadAsset(iconRef))
        {
            if (handle.IsSucceed)
                Debug.Log(handle.Asset.name);
        }

        // 异步加载单个子资产 / 全部同类型子资产
        using (AsyncSubAssetsHandle<Sprite> allSprites = VirtualFileSystem.LoadAllSubAssetsAsync<Sprite>("UI/Icons"))
        {
            await allSprites;
            if (allSprites.IsSucceed && allSprites.TryGet("Icon_Coin", out Sprite coin))
                Debug.Log(coin.name);
        }
    }

    // 3. 预制体双路径实例化
    public async UniTask InstantiatePrefabExampleAsync()
    {
        // 路径 A（托管计数）：直接 Destroy(go) 或 VirtualFileSystem.ReleaseInstance(go) 自动回收引用
        AsyncInstantiateHandle inst = VirtualFileSystem.InstantiateAsync("Characters/Hero");
        await inst;
        if (inst.IsSucceed)
            Destroy(inst.Instance);

        // 路径 B（手动管理）：适合对象池持有模板
        using (AsyncAssetHandle<GameObject> prefab = VirtualFileSystem.LoadAssetAsync<GameObject>("Effects/Hit"))
        {
            await prefab;
            if (prefab.IsSucceed)
            {
                GameObject go = Instantiate(prefab.Asset);
                Destroy(go);
            }
        }
    }

    // 4. Raw 原始文件（零提前读入内存，支持路径直读与流式读取）
    public async UniTask LoadRawFileExampleAsync()
    {
        using (AsyncRawAssetHandle raw = VirtualFileSystem.LoadRawFileAsync(configRawRef))
        {
            await raw;
            if (raw.IsSucceed)
            {
                string path = raw.FilePath;                 // 物理文件路径（可供 SQLite / VideoPlayer 直接打开）
                string text = raw.ReadAllText();            // 或 raw.ReadAllBytes(cacheInMemory: true)
                using (Stream fs = raw.OpenRead()) { /* 大文件流式读 */ }
                Debug.Log($"{path} ({text.Length} chars)");
            }
        }
    }

    // 5. 场景加载（原生 AllowSceneActivation 习惯，Unload 时自动回收包计数）
    public async UniTask LoadSceneExampleAsync()
    {
        AsyncSceneHandle scene = VirtualFileSystem.LoadSceneAsync(
            levelSceneRef,
            LoadSceneMode.Additive,
            allowSceneActivation: false);

        while (scene.Progress < 0.9f)
            await UniTask.Yield();

        scene.AllowSceneActivation = true;
        await scene;

        // 卸载场景直接调用 Unity 原生接口，VFS 通过 sceneUnloaded 自动回收引用计数
        await SceneManager.UnloadSceneAsync(scene.Scene);
    }

    // 6. 预下载、内存回收与磁盘缓存运维
    public async UniTask DownloadAndMaintenanceExampleAsync()
    {
        // Online 模式按目录前缀预下载
        VFSDownloadHandle dl = VirtualFileSystem.CreateDownloadByPrefix("Chapter2");
        if (dl.PendingPackageCount > 0)
        {
            dl.Start();
            await dl;
        }

        // 切大场景后按需卸载零引用 AssetBundle（不强制 GC.Collect）
        await VirtualFileSystem.UnloadUnusedAsync(unloadUnityUnusedAssets: false);

        // 业务按需主动清理非当前版本引用的旧包与旧清单
        ulong cacheBytes = VirtualFileSystem.GetPersistentCacheSizeBytes();
        Debug.Log($"当前持久化缓存: {VFSUtility.FormatBytes(cacheBytes)}");
        await VirtualFileSystem.ClearUnusedCacheAsync();
    }
}
```

</details>

---

## Windows 部署与服务端清单

- **本地目录与权限**：
  - 随包目录：`<AppData>/StreamingAssets/Nova/Windows/`
  - 持久化目录：`<AppRoot>/AssetFiles/`
  - 使用热更或离线补丁覆盖时，请将 Windows 客户端安装在**具备写入权限的目录**（避免安装到受 UAC 保护的 `C:\Program Files\` 下无管理员权限运行）。
- **远端 HTTP / CDN 配置建议**：
  - 服务端目录路径为 `<BaseUrl>/Windows/<AppVersion>/`（与构建输出及导出目录 100% 同构，直接整体上传即可）。
  - 建议对 `version.txt` 配置 **`Cache-Control: no-cache`**（客户端请求也已内置时间戳防缓存参数与去 BOM 处理）。
  - 建议对 `Packages/*.pkg` 与 `Manifest/<ResVersion>/*` 开启长缓存，并启用 HTTP **`Accept-Ranges: bytes`**（206 断点续传）；若服务端不支持 Range，客户端会自动降级为低内存整包流式下载。
- **游戏内排障**：在 `VFSInitOptions` 中开启 `EnableRuntimeMonitor = true` 后，运行期按 **`F9`**（可通过 `MonitorToggleKey` 自定义）打开/关闭悬浮监控窗，查看实时加载的包列表、引用计数、零引用包、场景列表与缓存占用。

---

## 已知边界与注意事项

| 项目 | 说明与建议 |
| --- | --- |
| **未激活态原生克隆边界** | 对处于未激活态（`activeInHierarchy == false`）的 VFS 托管实例调用 Unity 原生 `Object.Instantiate(go)` 时，Unity 不会立即触发 `Awake()` 补领引用；若原体销毁并执行 `UnloadUnusedAsync()` 后再激活克隆体，克隆体将失去资源依赖。激活态误克隆会触发自愈并打印 `Debug.LogWarning`。对象池或需克隆场景请使用路径 B（`LoadAsset` 持有模板），或统一调用 `VirtualFileSystem.Instantiate`。 |
| **同步加载边界** | 同步加载 API（`LoadAsset` / `LoadRawFile` / `LoadScene` / `Instantiate`）仅读取本地已就绪资源（支持同帧同步接管在途本地异步请求）；在 `Online` 模式下若目标包尚未下载到本地，同步调用会静默返回 `Failed`（不阻塞主线程），请改用对应 `*Async` 接口或先用 `IsLocallyReady` 检查。 |
| **`Single` 场景取消契约** | `LoadSceneAsync(..., LoadSceneMode.Single, allowSceneActivation: false)` 在依赖包加载阶段调用 `Cancel()` 会直接中止；一旦进入 Unity 原生 `SceneManager.LoadSceneAsync` 阶段，受限于引擎不可中止 `Single` 切场景，`Cancel()` 会将句柄置为 `Canceled` 并放行激活以防队列卡死，但无法阻止该场景激活（`Additive` 取消则会在放行后自动卸载）。 |
| **IL2CPP 代码裁剪 (`link.xml`)** | SBP 构建时会自动将生成的 `link.xml` 同步至 `Assets/VFS/Generated/link.xml`（内容未变不覆写磁盘），供 Unity IL2CPP Managed Code Stripping 直接读取。 |
| **Shader 变体覆盖** | 框架会自动收集项目依赖的自定义 `.shader` / `.shadergraph` / `.compute` / `.shadervariants` 并打入 `vfs_custom_shaders` 常驻包；如项目使用了运行期动态切换材质关键字，建议将对应 `ShaderVariantCollection` 加入 VFS 并保持 `WarmUpShaderVariants = true`。 |
| **跨平台规划** | 当前版本已完成 Windows PC 全链路与真机验证，并预置了 `VFSPlatform` 枚举、异步随包清单接口与 WebGL 同步拦截；Android / iOS / macOS / Linux / WebGL 存储适配层将按需后续补齐。 |

---

## 详细文档

- [架构设计规格书](Assets/VirtualFileSystemLab/Docs/VFS_V2_DesignSpec.md)：自动分包算法与大型 3D 工程压测依据、二进制清单结构、三模式状态流转、自适应下载暂停与三层回归测试体系。
