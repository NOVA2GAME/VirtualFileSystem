namespace Nova.VFS
{
    /// <summary>
    /// VFS 运行模式。
    /// 同一份构建产物可在启动时由业务动态选择模式，不固化在打包产物中。
    /// </summary>
    public enum VFSPlayMode : byte
    {
        /// <summary>
        /// 离线单机模式：优先持久化目录 AssetFiles，缺失或损坏时回退随包目录；不访问远端。
        /// </summary>
        Standalone = 0,

        /// <summary>
        /// 强联网模式：强制与远端同步版本与清单，远端不可用时初始化失败。
        /// </summary>
        Online = 1,

        /// <summary>
        /// 弱联网模式：启动时尝试一次全量热更（全部新包校验通过后原子切新版），失败或跳过则安全回退本地完整旧版；进入游戏后与纯离线完全一致。
        /// </summary>
        WeakOnline = 2
    }

    /// <summary>
    /// VFS 目标运行平台枚举（用于隔离不同平台的随包/构建/远端目录）。
    /// </summary>
    public enum VFSPlatform : byte
    {
        Windows = 0,
        Android = 1,
        iOS = 2,
        WebGL = 3,
        macOS = 4,
        Linux = 5
    }

    /// <summary>
    /// 资源句柄与操作执行状态。
    /// </summary>
    public enum VFSStatus : byte
    {
        None = 0,
        Loading = 1,
        Succeed = 2,
        Failed = 3,
        Canceled = 4
    }

    /// <summary>
    /// 资源包类别（一等公民区分，避免场景混包与 Raw 断层）。
    /// </summary>
    public enum VFSPackageType : byte
    {
        AssetBundle = 0,
        SceneBundle = 1,
        RawFile = 2
    }

    /// <summary>
    /// 清单中显式暴露的逻辑资源类型。
    /// </summary>
    public enum VFSAssetKind : byte
    {
        Asset = 0,
        Scene = 1,
        RawFile = 2
    }
}
