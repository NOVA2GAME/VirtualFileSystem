using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// 挂载于 VirtualFileSystem.Instantiate / InstantiateAsync 产出的实例根节点，
    /// 随物体 Destroy 或场景切换自动归还 VFS 引用计数；
    /// 同时提供“激活态原生误克隆自愈”：若业务对激活态实例误调原生 Object.Instantiate(go)，
    /// 克隆体会在 Awake() 自动检测并补领一份独立引用租约，避免原体销毁后克隆体变孤儿。
    /// </summary>
    [DisallowMultipleComponent]
    internal sealed class VFSInstanceReleaser : MonoBehaviour
    {
        [SerializeField, HideInInspector]
        private string vfsGuid;

        private HandleState handleState;
        private int handleGeneration;
        private bool initializedByVfs;
        private bool released;

        internal void Initialize(string guid, HandleState state, int generation)
        {
            hideFlags = HideFlags.HideInInspector;
            vfsGuid = guid ?? string.Empty;
            handleState = state;
            handleGeneration = generation;
            initializedByVfs = true;
            released = false;
        }

        private void Awake()
        {
            hideFlags = HideFlags.HideInInspector;

            // 激活态下被 Unity 原生 Object.Instantiate(go) 误克隆时：
            // 序列化的 vfsGuid 会被复制，而非序列化的 initializedByVfs 为 false，此时立即向已缓存资产补领租约。
            if (!initializedByVfs && !string.IsNullOrEmpty(vfsGuid))
            {
                if (VirtualFileSystem.TryAcquireCloneLease(vfsGuid, out HandleState cloneState, out int cloneGen))
                {
                    handleState = cloneState;
                    handleGeneration = cloneGen;
                    initializedByVfs = true;
                    released = false;
                    VFSDiagnosticsTracker.UpgradeHandleToInstance(
                        cloneState,
                        cloneGen,
                        gameObject,
                        VFSHandleOperationKind.CloneSelfHeal,
                        vfsGuid);
                    VFSDiagnosticsTracker.RecordEvent(
                        VFSDiagnosticEventLevel.Warning,
                        "Instance",
                        $"激活态原生误克隆自愈: '{name}' (GUID={vfsGuid})");
                    Debug.LogWarning(
                        $"[VFS] 检测到对托管实例 '{name}' (GUID={vfsGuid}) 直接调用了原生 Unity Object.Instantiate，" +
                        "已自动补领独立引用计数自愈；建议改用 VirtualFileSystem.Instantiate / InstantiateAsync（未激活对象无法自动自愈）。",
                        this);
                }
            }
        }

        internal void ReleaseImmediately()
        {
            if (released)
                return;

            released = true;
            HandleState state = handleState;
            int gen = handleGeneration;
            handleState = null;
            handleGeneration = 0;
            state?.Release(gen);
        }

        private void OnDestroy()
        {
            ReleaseImmediately();
        }
    }
}
