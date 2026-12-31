using System;
using System.Collections.Generic;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 轻量运行时诊断追踪器（internal）：
    /// - 严格随 VFSRuntimeMonitor 启停联动：IsActive == false 时所有追踪与事件入口仅做单次布尔判断直接返回，零分配、零内存常驻；
    /// - 不采集 StackTrace，仅记录 Basic 活跃句柄元数据（操作类型、路径、目标类型、存活时长、托管实例 GameObject 名称/激活态）与基线 Diff；
    /// - 维护固定容量环形缓冲，记录启动、失败、坏包回退、误克隆自愈与回收等关键健康事件。
    /// </summary>
    internal static class VFSDiagnosticsTracker
    {
        private const int MaxEventCapacity = 200;

        private sealed class ActiveHandleRecord
        {
            public long HandleId;
            public HandleState State;
            public int Generation;
            public VFSHandleOperationKind OperationKind;
            public bool IsAsync;
            public string VfsPath;
            public string PackageName;
            public string TargetTypeName;
            public float CreatedRealtime;
            public GameObject Instance;
            public string CachedInstanceName;
        }

        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<long, ActiveHandleRecord> ActiveHandles = new Dictionary<long, ActiveHandleRecord>(64);
        private static readonly HashSet<long> BaselineHandleIds = new HashSet<long>();
        private static readonly VFSDiagnosticEvent[] EventRing = new VFSDiagnosticEvent[MaxEventCapacity];

        private static bool isActive;
        private static bool hasBaseline;
        private static long nextHandleId;
        private static long nextEventSeq;
        private static int eventHead;
        private static int eventCount;

        public static bool IsActive => isActive;
        public static bool HasBaseline => hasBaseline;

        public static void SetActive(bool active)
        {
            if (isActive == active)
                return;

            isActive = active;
            if (!active)
                ClearAllData();
        }

        public static void ResetAll()
        {
            isActive = false;
            ClearAllData();
        }

        public static void ClearAllData()
        {
            lock (SyncRoot)
            {
                ActiveHandles.Clear();
                BaselineHandleIds.Clear();
                hasBaseline = false;
                Array.Clear(EventRing, 0, EventRing.Length);
                eventHead = 0;
                eventCount = 0;
            }
        }

        public static void TrackHandle(
            HandleState state,
            int generation,
            VFSHandleOperationKind operationKind,
            bool isAsync,
            string vfsPath,
            string packageName,
            string targetTypeName,
            GameObject instance = null)
        {
            if (!isActive || state == null || !state.IsValid(generation))
                return;

            lock (SyncRoot)
            {
                if (!isActive)
                    return;

                long existingId = state.TrackingId;
                if (existingId > 0 && ActiveHandles.TryGetValue(existingId, out ActiveHandleRecord existing))
                {
                    existing.OperationKind = operationKind;
                    existing.IsAsync = isAsync;
                    if (!string.IsNullOrEmpty(vfsPath))
                        existing.VfsPath = vfsPath;
                    if (!string.IsNullOrEmpty(packageName))
                        existing.PackageName = packageName;
                    if (!string.IsNullOrEmpty(targetTypeName))
                        existing.TargetTypeName = targetTypeName;
                    if (instance != null)
                    {
                        existing.Instance = instance;
                        existing.CachedInstanceName = instance.name;
                    }
                    return;
                }

                long id = ++nextHandleId;
                state.SetTrackingId(id);
                ActiveHandles.Add(id, new ActiveHandleRecord
                {
                    HandleId = id,
                    State = state,
                    Generation = generation,
                    OperationKind = operationKind,
                    IsAsync = isAsync,
                    VfsPath = vfsPath ?? string.Empty,
                    PackageName = packageName ?? string.Empty,
                    TargetTypeName = targetTypeName ?? string.Empty,
                    CreatedRealtime = SafeRealtimeNow(),
                    Instance = instance,
                    CachedInstanceName = instance != null ? instance.name : string.Empty
                });
            }
        }

        public static void UpgradeHandleToInstance(
            HandleState state,
            int generation,
            GameObject instance,
            VFSHandleOperationKind operationKind,
            string fallbackGuid = null)
        {
            if (!isActive || state == null || !state.IsValid(generation))
                return;

            lock (SyncRoot)
            {
                if (!isActive)
                    return;

                long id = state.TrackingId;
                if (id > 0 && ActiveHandles.TryGetValue(id, out ActiveHandleRecord rec))
                {
                    rec.OperationKind = operationKind;
                    rec.Instance = instance;
                    if (instance != null)
                        rec.CachedInstanceName = instance.name;
                    return;
                }

                id = ++nextHandleId;
                state.SetTrackingId(id);
                ActiveHandles.Add(id, new ActiveHandleRecord
                {
                    HandleId = id,
                    State = state,
                    Generation = generation,
                    OperationKind = operationKind,
                    IsAsync = false,
                    VfsPath = string.IsNullOrEmpty(fallbackGuid) ? string.Empty : $"guid:{fallbackGuid}",
                    PackageName = string.Empty,
                    TargetTypeName = nameof(GameObject),
                    CreatedRealtime = SafeRealtimeNow(),
                    Instance = instance,
                    CachedInstanceName = instance != null ? instance.name : string.Empty
                });
            }
        }

        public static void UntrackHandle(long trackingId)
        {
            if (trackingId <= 0)
                return;

            lock (SyncRoot)
            {
                ActiveHandles.Remove(trackingId);
                if (hasBaseline)
                    BaselineHandleIds.Remove(trackingId);
            }
        }

        public static void MarkBaseline()
        {
            if (!isActive)
                return;

            lock (SyncRoot)
            {
                BaselineHandleIds.Clear();
                foreach (long id in ActiveHandles.Keys)
                    BaselineHandleIds.Add(id);
                hasBaseline = true;
            }
        }

        public static void ClearBaseline()
        {
            lock (SyncRoot)
            {
                BaselineHandleIds.Clear();
                hasBaseline = false;
            }
        }

        public static void RecordEvent(VFSDiagnosticEventLevel level, string category, string message)
        {
            if (!isActive || string.IsNullOrEmpty(message))
                return;

            float rt = SafeRealtimeNow();
            string localTime = DateTime.Now.ToString("HH:mm:ss.fff");

            lock (SyncRoot)
            {
                if (!isActive)
                    return;

                long seq = ++nextEventSeq;
                EventRing[eventHead] = new VFSDiagnosticEvent(seq, rt, localTime, level, category ?? "VFS", message);
                eventHead = (eventHead + 1) % MaxEventCapacity;
                if (eventCount < MaxEventCapacity)
                    eventCount++;
            }
        }

        public static void ClearEvents()
        {
            lock (SyncRoot)
            {
                Array.Clear(EventRing, 0, EventRing.Length);
                eventHead = 0;
                eventCount = 0;
            }
        }

        public static IReadOnlyList<VFSHandleSnapshot> CaptureHandleSnapshots(float currentRealtime)
        {
            if (!isActive)
                return Array.Empty<VFSHandleSnapshot>();

            lock (SyncRoot)
            {
                if (ActiveHandles.Count == 0)
                    return Array.Empty<VFSHandleSnapshot>();

                var list = new List<VFSHandleSnapshot>(ActiveHandles.Count);
                List<long> staleIds = null;

                foreach (KeyValuePair<long, ActiveHandleRecord> kvp in ActiveHandles)
                {
                    ActiveHandleRecord rec = kvp.Value;
                    if (rec.State == null || !rec.State.IsValid(rec.Generation))
                    {
                        if (staleIds == null)
                            staleIds = new List<long>();
                        staleIds.Add(kvp.Key);
                        continue;
                    }

                    string instanceName = string.Empty;
                    bool instanceActive = false;
                    if (rec.Instance != null)
                    {
                        instanceName = rec.Instance.name;
                        rec.CachedInstanceName = instanceName;
                        instanceActive = rec.Instance.activeInHierarchy;
                    }
                    else if (!string.IsNullOrEmpty(rec.CachedInstanceName))
                    {
                        instanceName = $"{rec.CachedInstanceName} (Destroyed)";
                    }

                    float alive = Math.Max(0f, currentRealtime - rec.CreatedRealtime);
                    bool isNew = hasBaseline && !BaselineHandleIds.Contains(rec.HandleId);

                    list.Add(new VFSHandleSnapshot(
                        rec.HandleId,
                        rec.OperationKind,
                        rec.IsAsync,
                        rec.VfsPath,
                        rec.PackageName,
                        rec.TargetTypeName,
                        rec.State.Status,
                        alive,
                        instanceName,
                        instanceActive,
                        isNew));
                }

                if (staleIds != null)
                {
                    for (int i = 0; i < staleIds.Count; i++)
                    {
                        ActiveHandles.Remove(staleIds[i]);
                        BaselineHandleIds.Remove(staleIds[i]);
                    }
                }

                // 新建句柄排在前面，便于快速定位最近分配或基线后新增项
                list.Sort((a, b) => b.HandleId.CompareTo(a.HandleId));
                return list;
            }
        }

        public static IReadOnlyList<VFSDiagnosticEvent> CaptureRecentEvents()
        {
            if (!isActive)
                return Array.Empty<VFSDiagnosticEvent>();

            lock (SyncRoot)
            {
                if (eventCount == 0)
                    return Array.Empty<VFSDiagnosticEvent>();

                var result = new VFSDiagnosticEvent[eventCount];
                // 最新事件排在最前面
                for (int i = 0; i < eventCount; i++)
                {
                    int idx = (eventHead - 1 - i + MaxEventCapacity) % MaxEventCapacity;
                    result[i] = EventRing[idx];
                }
                return result;
            }
        }

        private static float SafeRealtimeNow()
        {
            try
            {
                return Time.realtimeSinceStartup;
            }
            catch
            {
                return 0f;
            }
        }
    }
}
