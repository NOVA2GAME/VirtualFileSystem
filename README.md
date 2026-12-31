<div align="center">

<img src="docs/media/banner.png" alt="Nova VirtualFileSystem Banner" width="100%" />

<br />

![Unity](https://img.shields.io/badge/Unity-2022.3%2B-000000?style=flat-square&logo=unity&logoColor=white)
![UPM](https://img.shields.io/badge/UPM-v1.5.1-16A34A?style=flat-square)
![SBP](https://img.shields.io/badge/Build-SBP%201.21.23-2563EB?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%20PC-7C3AED?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-F59E0B?style=flat-square)

**面向 Unity 的轻量级虚拟文件系统与资源热更框架**
<br />
以虚拟目录树与 GUID 弱引用屏蔽 AssetBundle 复杂度；内置自动依赖分包、SBP 增量构建、全链路同构版本管理、XML 配置化无参启动、离线 / 弱联网 / 强联网三模式运行、自适应断点续传与深色现代游戏内运行时全景监控面板。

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
      <sub><strong>虚拟目录树配置</strong>：多盘管理、物理引用目录、合包、三态 RawMode、子资产展开与双后端切换</sub>
    </td>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/build-deploy.png" alt="VFS 构建与部署工作台" width="100%" />
      <br />
      <sub><strong>构建与部署工作台</strong>：自主版本管理、差量导出、多应用历史排序、随包状态监控与启动配置页签</sub>
    </td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/analysis-panel.png" alt="VFS 依赖与分包分析面板" width="100%" />
      <br />
      <sub><strong>依赖与分包分析</strong>：分类筛选（含场景独占拆包）、4 色堆叠体积分布、强引用审计与虚拟滚动详情</sub>
    </td>
    <td align="center" valign="top" width="50%">
      <img src="docs/media/runtime-monitor.png" alt="游戏内运行时监控面板" width="100%" />
      <br />
      <sub><strong>游戏内深色 DevTools 监控面板</strong>：关闭态零开销，启用后实时洞察内存反向持有、句柄泄漏基线 Diff、磁盘覆盖率、下载态与健康流水</sub>
    </td>
  </tr>
</table>

---

## 核心特性

- **傻瓜式虚拟目录树配置**：通过 `VFSBrowser` 拖拽资产或挂载物理目录（自动同步增删改移），每个虚拟磁盘独立保存为极简扁平 XML（仅存 `Guid`），支持多路径映射同一资产（零冗余打包）、子资产展开预览与单文件三态 `RawMode`（`Asset` / `RawOnly` / `Asset + Raw`）。
- **零配置自动分包与依赖分析**：基于 `Scriptable Build Pipeline (SBP)` 自动区分 `AssetBundle` / `SceneBundle` / `RawFile`；默认 `2MB` 共享大包独立、`512KB` 纯叶子 8 桶确定性哈希、**超大场景（独占内联 `≥64MB`）纯叶子自动二次拆分（`≥16MB` 单文件独立 / 场景内物理目录聚包 / `≥128MB` 超重目录拆 8 桶 / `<2MB` 碎目录留内联，零冗余零造环）**（支持通过 `VFSBuildPipeline.SetGroupingOptions` 调整参数）、Tarjan 资产真环合并、SCC 原子级 Bundle 破环与终态 DAG 强校验、内置/自定义 Shader 与 MonoScript 常驻分离、SBP `link.xml` 自动同步至 `Assets/VFS/Generated/link.xml`，以及首包强引用审计。
- **全链路同构的业务自主版本控制**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用 **100% 同一套目录结构**（`version.txt + Manifest/<ResVersion>/ + Packages/*.pkg`）；支持跨全应用版本历史排序、全量/差量文件夹与 `.zip` 导出、删除版本 Fail-Closed 孤儿 `.pkg` 回收，以及修改 `version.txt` 秒级前进/回退。
- **配置化无参启动，一份产物三模式自由切换**：业务层唯一公开初始化入口 `VirtualFileSystem.InitAsync(...)`，彻底解耦构建产物与启动策略；真实后端自动从 `StreamingAssets/Nova/vfs_config.xml` 读取 `Standalone`（纯离线）、`WeakOnline`（启动全量热更落盘并更新 `version.txt` + 运行期离线）或 `Online`（强一致 + 预下载 / 边玩边下，不覆写离线 `version.txt`），支持交付包免重出包现场改配置应急热更与幂等初始化；初始化绝不擅自删除本地旧包，清理时机完全交由业务掌控。
- **现代异步 API 与自适应断点续传**：基于 `UniTask` 实现同步/异步句柄编译期彻底分离、同帧同步接管在途异步加载、预制体手动/托管双路径（含强类型组件 `Instantiate<T>`、激活态原生误克隆自愈告警）、原生 `AllowSceneActivation` 场景加载与 `sceneUnloaded` 自动回收、空闲零引用包内置自动卸载（`IdleUnloadDelaySeconds`）；HTTP 下载默认 206 Range 分块续传，遇非 Range 服务端 `200` 大包即刻中止内存探测并降级低内存流式写盘，具备跨上游共享下载消费者计数、暂停时长扣减速率与 Windows 杀毒软件短暂锁文件重试。
- **双后端调试与深色现代全景监控面板**：编辑器内一键切换 `AssetDatabase` 模拟（专注日常零打包开发，不依赖随包配置文件）与真实 AB/远端后端；内置纯代码自绘的深色 DevTools 风格 `VFSRuntimeMonitor`（关闭态零开销、零追踪；启用后自动联动 Basic 句柄追踪、基线泄漏 Diff、包级反向持有链 `HeldBy`、后台异步磁盘覆盖率与可清理空间拆解、在途下载进度及健康事件流水，点击顶部悬浮胶囊即可展开并自由缩放）。

---

## 整体架构

```mermaid
flowchart TD
    Biz["业务层调用"] --> Facade["VirtualFileSystem 静态入口"]
    Biz --> Ref["VFSAssetReference / SceneRef / RawRef (GUID)"]
    Ref --> Facade

    Facade --> Backend{"运行后端"}
    Backend -->|"Editor 模拟（免配置直通）"| EdBack["EditorAssetDatabaseBackend"]
    Backend -->|"Player / Editor 真实 AB"| Config["VFSBootConfigLoader (StreamingAssets/Nova/vfs_config.xml)"]
    Config --> RtBack["RuntimeBundleBackend"]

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
3. 输入仓库地址并附带插件子目录路径（GitHub 主仓库与 Gitee 国内镜像二选一）：

```text
# GitHub
https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem

# Gitee 镜像（国内网络推荐）
https://gitee.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem
```

如需锁定特定版本标签、分支或提交，在末尾追加 `#<tag-or-branch>`：

```text
# GitHub
https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.5.1

# Gitee 镜像
https://gitee.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.5.1
```

### 方式二：编辑 `Packages/manifest.json`

在目标 Unity 工程的 `Packages/manifest.json` 的 `dependencies` 中添加（GitHub 与 Gitee 镜像任选其一）：

```json
{
  "dependencies": {
    "cn.nova2.vfs": "https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.5.1"
  }
}
```

或使用 Gitee 镜像：

```json
{
  "dependencies": {
    "cn.nova2.vfs": "https://gitee.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.5.1"
  }
}
```

### 程序集与命名空间

- 业务运行时程序集（`.asmdef`）按需引用 `Nova.VirtualFileSystem`，代码命名空间为 `Nova.VFS`。
- 编辑器扩展程序集按需引用 `Nova.VirtualFileSystem.Editor`，代码命名空间为 `Nova.VFS.Editor`。
- 未划分 `.asmdef` 的默认工程（`Assembly-CSharp`）会自动引用上述程序集。

---

## 快速开始：三步接入

1. **配置资产**：打开顶部菜单 **`VFS > 虚拟文件系统`**，点击左上角 `+`（或右键空白区域）新建虚拟磁盘，将资产或文件夹拖入目录树，配置会自动保存到 `Assets/VFS/*.xml`。
2. **构建与生成启动配置**：
   - 点击 `VFSBrowser` 顶部工具栏最右侧的 **构建与分析** 图标按钮打开 `VFS 构建与分析` 窗口，在「构建与部署」页确认 `应用版本 (AppVersion)` 并输入本次 `资源版本 (ResVersion)`，点击 **`一键构建资源包`**；按需在历史版本行点击 **`全量导出 ▾ > 覆盖到 StreamingAssets 目录`** 或导出上传至 HTTP 服务器。
   - 切换至窗口内 **`启动配置`** 页签，选择运行模式（如 `Standalone` / `WeakOnline` / `Online`，`Standalone` 模式下也可提前预填远端配置作为备用参数）并点击 **`生成并保存配置`**，写出 `Assets/StreamingAssets/Nova/vfs_config.xml`（真实运行后端必选；Editor `AssetDatabase` 模拟后端可免配置直接开发）。
3. **无参启动初始化**：在游戏入口场景中直接无参调用 `VirtualFileSystem.InitAsync()`，随后即可按虚拟路径或弱引用加载任意资源；运行期动态参数由业务代码按需通过 API 覆盖。

```csharp
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;

public class GameBoot : MonoBehaviour
{
    private async UniTaskVoid Start()
    {
        // 唯一公开无参启动入口：真实后端自动读取 StreamingAssets/Nova/vfs_config.xml
        await VirtualFileSystem.InitAsync();

        // 运行期动态参数由业务按需覆盖（默认均为关闭/0）
        if (Debug.isDebugBuild)
            VFSRuntimeMonitor.SetEnabled(true); // 顶部显示可点击悬浮标题条，点击展开监控窗口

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
- **Editor 后端切换与构建分析入口**：搜索栏右侧信号图标（`d_SignalReceiver Icon`）默认走 `AssetDatabase` 模拟（零打包开销，且不依赖 `vfs_config.xml`），点击橙色高亮切换为**真实 AB / 远端后端**，可在 Editor PlayMode 按 `vfs_config.xml` 完整联调真实打包产物与热更流程；其右侧工具图标按钮点击直接打开独立的 `VFS 构建与分析` 窗口。
- **Inspector 弱引用**：在脚本中声明 `VFSAssetReference<T>`、`VFSSceneReference` 或 `VFSRawReference`，仅序列化 GUID（不产生场景硬引用）；右侧选择钮带淡绿色底色便于与原生强引用区分，数组/`List` 元素省略无意义的 GUID 标签；点击字段同时联动 Ping 定位 Project 原资产与已打开的 `VFSBrowser` 目录树节点（含子资产）；未入库资产支持下拉选择当前已有虚拟磁盘加入（同盘已有资产跨 `Asset`/`Raw` 时自动就地升级 `AssetAndRaw`）。

### 2. 构建与分析窗口（由 `VFSBrowser` 工具栏入口打开）
- **构建与部署（Tab 0）**：
  - **构建配置**：同步编辑 `应用版本 (AppVersion)`（即 `PlayerSettings.bundleVersion`）、手动指定 `资源版本 (ResVersion)`（防覆盖同名历史版本），并列提供 **`试算分析`**（显示最近分析时间）与 **`一键构建资源包`**。
  - **差量导出**：按 **`应用`** → **`基准` → `目标`** 实时计算变更包数与体积，一键导出差量文件夹或 `.zip`。
  - **历史版本**：展示全应用版本的历史构建（5 列均支持点击表头排序，各应用最新版带绿点标识）；行内提供 **`全量导出 ▾`**（文件夹 / `.zip` / 覆盖到 `StreamingAssets`）与 **`删除版本`**（自动联动回收零引用的孤儿 `.pkg`）。
  - **随包状态条**：窗口底部实时显示 `StreamingAssets/Nova/{Platform}/` 当前存放的版本、包完整度（空 / 完整 / 部分随包 / 应用版本不匹配警告），并提供一键 `清空随包` 与 `打开`（与 `vfs_config.xml` 平级隔离，清空/覆盖随包不会误删启动配置文件）。
- **依赖与分包分析（Tab 1）**：
  - 展示总包数、预估总体积、共享包统计、**包分类构成**（点击分类行联动筛选）、**包体积分布**（4 色堆叠柱状图：显式 / 共享 / 场景 / Raw，悬停看明细）、**首包强引用冲突告警**，以及可排序多列表格与包详情检视器（包含资产/内联列表支持按体积、路径、类型排序与类型体积占比筛选，上下游依赖链支持多维排序与一键跳转，大包列表内置视口裁剪虚拟滚动）。
- **启动配置（Tab 2）**：
  - 可视化编辑 `Assets/StreamingAssets/Nova/vfs_config.xml` 中的 6 个启动底层参数（`PlayMode`、`RemoteBaseUrl`、`AppendPlatformAndAppVersion`、`MaxConcurrentDownloads`、`AutoLoadResidentShaders`、`WarmUpShaderVariants`），采用**脏标记 (`*`) + 显式保存按钮**，并内置远端拼接路径样式提示、最终请求 URL 实时预览、内联校验与模式场景说明；`Standalone` 模式下仍允许预填并保存远端配置作为冗余备用参数（运行期不发起网络请求），便于现场仅改 `PlayMode` 即可切为联网热更。
  - 运行期动态参数（`LogLoadErrors`、`IdleUnloadDelaySeconds`、`EnableRuntimeMonitor`）不在面板公开，保存时直接按代码默认值输出至 `<Runtime>` 节点。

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

### 启动配置文件（`StreamingAssets/Nova/vfs_config.xml`）

配置文件位于 `StreamingAssets/Nova/` 下，与平台随包资源目录 `StreamingAssets/Nova/{Platform}/` 平级隔离（覆盖或清空随包资源时绝不会误删），全平台统一读取，UTF-8 无 BOM、带缩进与中文注释：

```xml
<?xml version="1.0" encoding="utf-8"?>
<!-- Nova VFS 启动配置文件（StreamingAssets/Nova/vfs_config.xml） -->
<VFSConfig>
  <!-- 启动底层参数：修改后需重启应用（或 Shutdown 后重新 InitAsync）生效 -->
  <Boot>
    <PlayMode>Standalone</PlayMode>
    <RemoteBaseUrl></RemoteBaseUrl>
    <AppendPlatformAndAppVersion>true</AppendPlatformAndAppVersion>
    <AutoLoadResidentShaders>true</AutoLoadResidentShaders>
    <WarmUpShaderVariants>true</WarmUpShaderVariants>
    <MaxConcurrentDownloads>4</MaxConcurrentDownloads>
  </Boot>
  <!-- 运行期默认参数：启动时作为初始值生效，运行期可通过 VFS API 动态修改 -->
  <Runtime>
    <LogLoadErrors>false</LogLoadErrors>
    <IdleUnloadDelaySeconds>0</IdleUnloadDelaySeconds>
    <EnableRuntimeMonitor>false</EnableRuntimeMonitor>
  </Runtime>
</VFSConfig>
```

> [!IMPORTANT]
> **Fail-Loud 强校验防呆**：真实运行后端启动时必须存在有效的 `vfs_config.xml`。解析器自动兼容 Windows 记事本保存的 UTF-8 BOM 与大小写不敏感值；遇到文件缺失、XML 语法错误、未知/拼错字段、重复节点、非法枚举或联网模式未填合法 `http://`/`https://` 地址时，均会**立即抛出携带完整文件路径与原因的异常**，绝不静默回退 `Standalone`。

### 三种运行模式对比

| 模式 | 启动联网 | 运行期下载 | 断网 / 失败行为 | 适用场景 |
| --- | :---: | :---: | --- | --- |
| `Standalone` | 不联网 | 禁止 | `AssetFiles` 优先；版本不匹配/缺包时安全回退 `StreamingAssets` | 纯单机 / 内网离线 / U 盘拷贝更新 |
| `WeakOnline` | 尝试全量热更 | 禁止（进入后纯离线） | 提交前校验未认证持久化包完整度；断网、报错或用户跳过均安全回退本地完整旧版（`IsFallbackOffline == true`）并保留断点 | 弱网客户端、**远程测完零重出包切离线交付**、**离线包改配置应急拉补丁后再切回离线** |
| `Online` | 必须拉取最新清单 | 允许（预下载 + 边玩边下） | 仅缓存远端清单不覆写离线 `version.txt`；失败直接抛异常，绝不静默降级 | 强一致网游、大包体按需边玩边下（不适合同步后直接改回离线） |

> [!NOTE]
> **旧包清理策略**：无论以哪种模式启动，初始化与热更阶段**均不默认自动删除本地旧包与旧清单**（确保同版本多模式混切启动或离线回退不被破坏）。业务可在合适时机主动调用 `await VirtualFileSystem.ClearUnusedCacheAsync()` 回收空间。

---

## 常用代码 API 速查

> 完整业务层 API 分组速查表见 **[业务层 API 速查手册（API_Reference.md）](Assets/VirtualFileSystem/Documentation~/API_Reference.md)**。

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

    // 1. 无参配置化初始化（唯一公开入口；支持可选 WeakOnline 进度回调与幂等重复调用）
    public async UniTask InitAsync(CancellationToken ct)
    {
        // 业务层无需关心当前 vfs_config.xml 配的是 Standalone / WeakOnline / Online：
        // - 配置为 Standalone / Online 时，onWeakOnlineUpdateAsync 不会触发；
        // - 配置为 WeakOnline 且检测到新补丁时自动触发回调（不传回调则静默全量更新）；
        // - 若 VFS 已完成初始化，再次调用 InitAsync 会打印 Warning 并安全忽略返回。
        await VirtualFileSystem.InitAsync(
            onWeakOnlineUpdateAsync: async dl =>
            {
                Debug.Log($"待更新 {dl.PendingPackageCount} 个包，共 {VFSUtility.FormatBytes(dl.TotalBytes)}");
                dl.Start();
                while (!dl.IsDone)
                {
                    // 更新 UI 进度条: dl.Progress / dl.SpeedBytesPerSecond
                    // 如需暂停/恢复/跳过：dl.Pause() / dl.Resume() / dl.Cancel()
                    await UniTask.Yield();
                }
            },
            ct: ct);

        // 运行期动态参数可随时按业务需要覆盖
        VirtualFileSystem.LogLoadErrors = Debug.isDebugBuild;
        VirtualFileSystem.IdleUnloadDelaySeconds = 30f; // 等价于 VirtualFileSystem.SetIdleUnloadDelay(30f)
        VFSRuntimeMonitor.SetEnabled(Debug.isDebugBuild); // 启用顶部悬浮标题条（点击展开）；也可直接 VFSRuntimeMonitor.Show()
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

    // 3. 预制体双路径实例化（支持 GameObject 与强类型 Component，亦可通过弱引用扩展方法调用）
    public async UniTask InstantiatePrefabExampleAsync()
    {
        // 路径 A（托管计数）：直接 Destroy(go) 或 VirtualFileSystem.ReleaseInstance 自动回收引用
        AsyncInstantiateHandle inst = VirtualFileSystem.InstantiateAsync("Characters/Hero");
        await inst;
        if (inst.IsSucceed)
            Destroy(inst.Instance);

        // 强类型组件实例化（或直接 panelRef.InstantiateAsync()）
        AsyncInstantiateHandle<Canvas> uiInst = VirtualFileSystem.InstantiateAsync<Canvas>("UI/MainCanvas");
        await uiInst;
        if (uiInst.IsSucceed)
            VirtualFileSystem.ReleaseInstance(uiInst.Instance);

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

        // 业务按需主动清理非当前版本引用的旧包与旧清单，或后台异步查询本地磁盘覆盖率
        ulong cacheBytes = VirtualFileSystem.GetPersistentCacheSizeBytes();
        VFSDiskCoverageSnapshot diskCov = await VirtualFileSystem.RefreshDiskCoverageAsync();
        Debug.Log($"持久化缓存: {VFSUtility.FormatBytes(cacheBytes)}，清单本地就绪: {diskCov.LocalReadyPackages}/{diskCov.TotalManifestPackages}");
        await VirtualFileSystem.ClearUnusedCacheAsync();

        // 句柄泄漏定位：切场景前后配合 Monitor 基线对比
        VFSRuntimeMonitor.MarkBaseline();
        VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
        Debug.Log($"已加载包: {snap.Packages.Count}，活跃句柄: {snap.Handles.Count}");
    }
}
```

</details>

---

## Windows 部署与服务端清单

- **本地目录与权限**：
  - 启动配置文件：`<AppData>/StreamingAssets/Nova/vfs_config.xml`（明文 XML，Windows 交付包可在现场手工修改实现免重出包离线 ↔ 弱联网切换）
  - 随包资源目录：`<AppData>/StreamingAssets/Nova/Windows/`
  - 持久化目录：`<AppRoot>/AssetFiles/`
  - 使用热更或离线补丁覆盖时，请将 Windows 客户端安装在**具备写入权限的目录**（避免安装到受 UAC 保护的 `C:\Program Files\` 下无管理员权限运行）。
- **远端 HTTP / CDN 配置建议**：
  - 服务端目录路径为 `<BaseUrl>/Windows/<AppVersion>/`（当 `AppendPlatformAndAppVersion = true` 时自动拼接，与构建输出及导出目录 100% 同构，直接整体上传即可；若使用扁平单版本直链目录可将 `AppendPlatformAndAppVersion` 设为 `false`）。
  - 建议对 `version.txt` 配置 **`Cache-Control: no-cache`**（客户端请求也已内置时间戳防缓存参数与去 BOM 处理）。
  - 建议对 `Packages/*.pkg` 与 `Manifest/<ResVersion>/*` 开启长缓存，并启用 HTTP **`Accept-Ranges: bytes`**（206 断点续传）；若服务端不支持 Range，客户端会自动降级为低内存整包流式下载。
- **游戏内全景排障**：在代码中调用 `VFSRuntimeMonitor.SetEnabled(true)`（或现场手工将 `vfs_config.xml` 中 `<EnableRuntimeMonitor>` 改为 `true` 重启，会在初始化前自动前置激活，从第 0 帧记录启动热更与回退事件）后，屏幕顶部会显示深色紧凑状态胶囊 **`Nova VFS`**，点击展开完整 DevTools 监控窗口（含三联 KPI 概览卡与 `Packages` / `Handles & Assets` / `Disk` / `Downloads` / `Scenes & Log` 五页签，支持反向持有链 `HeldBy` 溯源、句柄 `Mark Baseline / Only New` 泄漏定位、后台异步磁盘覆盖率与可清理空间拆解，以及右下角自由缩放）；点击右上角 `×` 或调用 `Hide()` 折叠回胶囊，调用 `SetEnabled(false)` 彻底关闭并释放纹理与追踪表。

---

## 已知边界与注意事项

| 项目 | 说明与建议 |
| --- | --- |
| **切平台出包约定（重要）** | 分包阈值与依赖分析页的「预估体积」优先读取当前激活平台（`EditorUserBuildSettings.activeBuildTarget`）在 `Library/Artifacts/` 下的导入产物大小（`RawFile` 与 `.unity`/`.prefab`/`.mat`/`.asset` 等原生序列化资产取原文件大小）。执行试算分析或构建资源包（含 CI 脚本调用 `VFSBuildPipeline.Build`）前，**请先将 Unity 工程切换至目标构建平台**，以确保导入体积与目标平台保持一致。 |
| **配置文件与双后端边界** | 真实运行后端（Player 与 Editor 真实 AB 模式）强依赖 `StreamingAssets/Nova/vfs_config.xml`，缺失或配置非法时直接抛异常（Fail-Loud）；Editor `AssetDatabase` 模拟后端专注日常零打包开发，不读取也不依赖该文件。 |
| **幂等与并发重入契约** | `VirtualFileSystem` 已完成初始化后再次调用 `InitAsync` 会打印 `Debug.LogWarning` 并安全忽略返回；若前一次 `InitAsync` 仍在进行中发生并发重入，则直接抛出 `InvalidOperationException`。如需切换模式或重新加载配置，须先显式调用 `VirtualFileSystem.Shutdown()`。 |
| **未激活态原生克隆边界** | 对处于未激活态（`activeInHierarchy == false`）的 VFS 托管实例调用 Unity 原生 `Object.Instantiate(go)` 时，Unity 不会立即触发 `Awake()` 补领引用；若原体销毁并执行 `UnloadUnusedAsync()` 后再激活克隆体，克隆体将失去资源依赖。激活态误克隆会触发自愈并打印 `Debug.LogWarning`。对象池或需克隆场景请使用路径 B（`LoadAsset` 持有模板），或统一调用 `VirtualFileSystem.Instantiate`。 |
| **同步加载边界** | 同步加载 API（`LoadAsset` / `LoadRawFile` / `LoadScene` / `Instantiate`）仅读取本地已就绪资源（支持同帧同步接管在途本地异步请求）；在 `Online` 模式下若目标包尚未下载到本地，同步调用会静默返回 `Failed`（不阻塞主线程），请改用对应 `*Async` 接口或先用 `IsLocallyReady` 检查。 |
| **`Single` 场景取消契约** | `LoadSceneAsync(..., LoadSceneMode.Single, allowSceneActivation: false)` 在依赖包加载阶段调用 `Cancel()` 会直接中止；一旦进入 Unity 原生 `SceneManager.LoadSceneAsync` 阶段，受限于引擎不可中止 `Single` 切场景，`Cancel()` 会将句柄置为 `Canceled` 并放行激活以防队列卡死，但无法阻止该场景激活（`Additive` 取消则会在放行后自动卸载）。 |
| **IL2CPP 代码裁剪 (`link.xml`)** | SBP 构建时会自动将生成的 `link.xml` 同步至 `Assets/VFS/Generated/link.xml`（内容未变不覆写磁盘），供 Unity IL2CPP Managed Code Stripping 直接读取。 |
| **Shader 变体覆盖** | 框架会自动收集项目依赖的自定义 `.shader` / `.shadergraph` / `.compute` / `.shadervariants` 并打入 `vfs_custom_shaders` 常驻包；如项目使用了运行期动态切换材质关键字，建议将对应 `ShaderVariantCollection` 加入 VFS 并保持 `WarmUpShaderVariants = true`。 |
| **跨平台规划** | 当前版本已完成 Windows PC 全链路与真机验证，并预置了 `VFSPlatform` 枚举、异步随包清单接口与 WebGL 同步拦截；Android / iOS / macOS / Linux / WebGL 存储适配层将按需后续补齐。 |

---

## 详细文档

- [业务层 API 速查手册](Assets/VirtualFileSystem/Documentation~/API_Reference.md)：按业务场景分组的完整公开 API 参考与句柄能力对照表（随 UPM 包分发）。
- [架构设计规格书](Assets/VirtualFileSystemLab/Docs/VFS_V2_DesignSpec.md)：自动分包算法与大型 3D 工程压测依据、二进制清单结构、三模式状态流转、自适应下载暂停与三层回归测试体系。
