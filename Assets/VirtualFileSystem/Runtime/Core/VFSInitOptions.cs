using System;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// VirtualFileSystem.InitAsync 初始化选项。
    /// </summary>
    public sealed class VFSInitOptions
    {
        /// <summary>运行模式（离线 Standalone / 强联网 Online / 弱联网 WeakOnline）。</summary>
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
        /// 加载失败时是否自动打印 Debug.LogError。
        /// 默认 false（静默返回 Status == Failed 的句柄，由业务层按需处理）。
        /// </summary>
        public bool LogLoadErrors { get; set; }

        /// <summary>
        /// 是否允许激活游戏内运行时监控面板（支持真机与 Editor GameView）。
        /// 默认 false，防止正式发版被玩家按快捷键误打开调试窗口。
        /// </summary>
        public bool EnableRuntimeMonitor { get; set; }

        /// <summary>开启 EnableRuntimeMonitor 后用于切换监控面板显示/隐藏的快捷键（默认 F9；设 KeyCode.None 则仅通过代码 API 开关）。</summary>
        public KeyCode MonitorToggleKey { get; set; } = KeyCode.F9;

        /// <summary>
        /// 是否在初始化时自动加载常驻着色器包（vfs_builtin_shaders / vfs_custom_shaders）。
        /// 注意：vfs_monoscripts 体积很小，始终在初始化时尝试预加载；
        /// 若在线热更希望先走预下载进度条，可将此项设为 false，下载后再调用 PreloadResidentShadersAsync。
        /// </summary>
        public bool AutoLoadResidentShaders { get; set; } = true;

        /// <summary>加载常驻自定义 Shader 包后是否自动 WarmUp ShaderVariantCollection。</summary>
        public bool WarmUpShaderVariants { get; set; } = true;

        /// <summary>
        /// 0 引用包空闲自动卸载延迟（秒）；大于 0 时框架自动启用内置轮询驱动按期回收，无需业务手动轮询；
        /// &lt;= 0 表示关闭自动回收，仅由显式 UnloadUnusedAsync 触发。
        /// </summary>
        public float IdleUnloadDelaySeconds { get; set; }

        /// <summary>批量预下载默认并发数。</summary>
        public int MaxConcurrentDownloads { get; set; } = 4;
    }
}
