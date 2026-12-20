# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
