using System;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    /// <summary>
    /// 内部初始化选项（由 VFSBootConfig 解析构建，或供测试程序集注入 Mock 远端源使用；业务层统一使用无参 VirtualFileSystem.InitAsync）。
    /// </summary>
    internal sealed class VFSInitOptions
    {
        // ==================== 启动底层不可变参数（Boot） ====================

        /// <summary>运行模式（离线 Standalone / 弱联网 WeakOnline / 强联网 Online）。</summary>
        public VFSPlayMode PlayMode { get; set; } = VFSPlayMode.Standalone;

        /// <summary>远端文件源（Online 与 WeakOnline 模式必填）。</summary>
        public IRemoteFileSource RemoteFileSource { get; set; }

        /// <summary>
        /// 弱联网模式（WeakOnline）启动检测到有新包/缺包时的更新 UI 回调：
        /// 回调收到尚未 Start() 的 VFSDownloadHandle，业务可读取 TotalBytes / PendingPackageCount 展示弹窗或进度条，
        /// 并调用 Start() / Pause() / Resume() / Cancel()（点击“跳过更新”调用 Cancel() 即可自动回退本地完整旧版）。
        /// 若不设置此回调，WeakOnline 将自动静默执行全量更新。
        /// </summary>
        public Func<VFSDownloadHandle, UniTask> OnWeakOnlineUpdateAsync { get; set; }

        /// <summary>
        /// 是否在初始化时自动加载常驻着色器包（vfs_builtin_shaders / vfs_custom_shaders）。
        /// 注意：vfs_monoscripts 体积很小，始终在初始化时尝试预加载；
        /// 若在线热更希望先走预下载进度条，可将此项设为 false，下载后再调用 PreloadResidentShadersAsync。
        /// </summary>
        public bool AutoLoadResidentShaders { get; set; } = VFSBootConfig.DefaultAutoLoadResidentShaders;

        /// <summary>加载常驻自定义 Shader 包后是否自动 WarmUp ShaderVariantCollection。</summary>
        public bool WarmUpShaderVariants { get; set; } = VFSBootConfig.DefaultWarmUpShaderVariants;

        /// <summary>批量预下载默认并发数。</summary>
        public int MaxConcurrentDownloads { get; set; } = VFSBootConfig.DefaultMaxConcurrentDownloads;

        // ==================== 运行期可调参数初始默认值（Runtime） ====================

        /// <summary>
        /// 加载失败时是否自动打印 Debug.LogError（默认 false；运行期可通过 VirtualFileSystem.LogLoadErrors 动态修改）。
        /// </summary>
        public bool LogLoadErrors { get; set; } = VFSBootConfig.DefaultLogLoadErrors;

        /// <summary>
        /// 0 引用包空闲自动卸载延迟（秒）；大于 0 时框架自动启用内置轮询驱动按期回收；
        /// &lt;= 0 表示关闭自动回收（默认 0；运行期可通过 VirtualFileSystem.SetIdleUnloadDelay / IdleUnloadDelaySeconds 动态修改）。
        /// </summary>
        public float IdleUnloadDelaySeconds { get; set; } = VFSBootConfig.DefaultIdleUnloadDelaySeconds;

        /// <summary>
        /// 是否启用游戏内运行时监控悬浮标题条（默认 false；运行期可通过 VFSRuntimeMonitor.SetEnabled 动态修改）。
        /// </summary>
        public bool EnableRuntimeMonitor { get; set; } = VFSBootConfig.DefaultEnableRuntimeMonitor;
    }
}
