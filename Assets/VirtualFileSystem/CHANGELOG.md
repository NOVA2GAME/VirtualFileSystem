# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-20

### Added
- **虚拟目录树与弱引用系统**：提供 `VFSBrowser` 编辑器目录树（多磁盘分 XML 持久化、物理引用目录自动同步、子资产只读展开、单文件三态 `RawMode`、`MergeBundle` 合并打包、首包强引用审计），以及强类型弱引用 `VFSAssetReference<T>` / `VFSSceneReference` / `VFSRawReference` 与专属选择器。
- **自动依赖分包与 SBP 构建管线**：基于 `com.unity.scriptablebuildpipeline` 实现零配置自动分包（`2MB` 共享大包独立 / `512KB` 纯叶子 8 桶哈希 / Tarjan 资产真环合并 / Bundle 级 DAG 自动破环 / 内置与自定义 Shader 及 MonoScript 常驻分离），并配套 `VFSAnalysisWindow` 独立「构建与分析」窗口（支持试算分析、4 色堆叠体积分布、多列排序包表与上下游依赖链跳转）。
- **业务自主版本控制与全链路同构目录**：构建仓库、远端 HTTP、随包目录（`StreamingAssets`）、持久化目录（`AssetFiles`）与导出包采用统一结构（`version.txt + Manifest/<ResVersion>/ + Packages/*.pkg`），支持跨全应用版本历史管理、全量/差量文件夹与 `.zip` 导出、随包状态实时监控、删除版本自动回收孤儿 `.pkg`，以及手动修改 `version.txt` 秒级前进/回退。
- **现代异步运行时 API 与三模式热更**：基于 `UniTask` 实现同步/异步句柄彻底分离、`LoadAsset`/`LoadSubAsset`/`LoadAllSubAssets`、预制体手动与托管双路径（含激活态误克隆自愈）、统一 `RawAssetHandle`、原生习惯 `AllowSceneActivation` 场景加载与 `sceneUnloaded` 自动回收；支持 `Standalone` / `WeakOnline` / `Online` 三模式运行时切换、HTTP 206 Range 断点续传与 HTTP 200 流式自动降级、策略 X 跨上游共享包消费者计数，以及防杀毒软件短暂锁文件重试与 `version.txt` 防 CDN 缓存。
- **游戏内零常驻开销监控面板**：提供纯 Runtime IMGUI 的 `VFSRuntimeMonitor`（默认 `F9` 唤起，隐藏态零 `OnGUI` 开销），实时查看活跃包、引用计数、场景与持久化缓存占用。
