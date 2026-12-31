using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 游戏内运行时监控面板（纯 Runtime IMGUI，零 UGUI/Prefab/外部资源依赖，不依赖旧 Input 快捷键系统）：
    /// - 默认关闭（IsEnabled == false），关闭时不挂载组件、不追踪句柄、不记录流水，零 OnGUI 与内存开销；
    /// - 启用后（VFSRuntimeMonitor.SetEnabled(true) 或配置 EnableRuntimeMonitor = true）自动联动激活 Basic 句柄追踪与健康流水，
    ///   在屏幕顶部显示紧凑深色悬浮胶囊，点击展开完整的深色 DevTools 监控窗口（内存 / 磁盘 / 下载 / 句柄基线 Diff / 场景与流水）；
    /// - 点击窗口右上角 X 或调用 Hide() 折叠回悬浮胶囊；调用 SetEnabled(false) 彻底关闭并释放自绘纹理与追踪表。
    /// </summary>
    public sealed class VFSRuntimeMonitor : MonoBehaviour
    {
        private static VFSRuntimeMonitor instance;
        private static VFSRuntimeMonitorOverlay overlay;
        private static bool isEnabled;
        private static bool isExpanded;

        /// <summary>是否已启用监控（true 时顶部显示悬浮状态胶囊或展开窗口，同时激活 Basic 句柄追踪与健康流水）。</summary>
        public static bool IsEnabled => isEnabled;

        /// <summary>完整监控窗口当前是否处于展开显示状态。</summary>
        public static bool IsExpanded => isEnabled && isExpanded;

        /// <summary>完整监控窗口当前是否可见（等价于 IsExpanded）。</summary>
        public static bool IsVisible => IsExpanded;

        /// <summary>当前是否已设置句柄泄漏对比基线。</summary>
        public static bool HasBaseline => VFSDiagnosticsTracker.HasBaseline;

        internal static void Configure(bool enableMonitor)
        {
            SetEnabled(enableMonitor);
        }

        /// <summary>
        /// 运行期动态开启或关闭监控悬浮条/面板（同时联动 Basic 句柄追踪与健康流水）。
        /// 开启后默认以顶部悬浮状态胶囊形态显示，点击即可展开完整监控窗口；关闭后彻底移除 UI 并清空追踪数据。
        /// </summary>
        public static void SetEnabled(bool enabled)
        {
            if (!enabled)
            {
                Shutdown();
                return;
            }

            isEnabled = true;
            VFSDiagnosticsTracker.SetActive(true);
            if (VirtualFileSystem.IsInitialized)
                VirtualFileSystem.RefreshDiskCoverageAsync().Forget();

            if (Application.isPlaying)
            {
                EnsureInstance();
                overlay?.MarkDirty();
            }
        }

        /// <summary>启用并立即展开完整监控窗口。</summary>
        public static void Show()
        {
            isEnabled = true;
            isExpanded = true;
            VFSDiagnosticsTracker.SetActive(true);
            if (VirtualFileSystem.IsInitialized)
                VirtualFileSystem.RefreshDiskCoverageAsync().Forget();

            if (!Application.isPlaying)
                return;

            EnsureInstance();
            if (overlay != null)
            {
                overlay.enabled = true;
                overlay.MarkDirty();
            }
        }

        /// <summary>收起完整监控窗口回到顶部悬浮状态胶囊（如需连悬浮条一并关闭请调用 SetEnabled(false)）。</summary>
        public static void Hide()
        {
            isExpanded = false;
        }

        /// <summary>切换监控窗口的展开/收起状态（若尚未启用则启用并展开）。</summary>
        public static void Toggle()
        {
            if (!isEnabled || !isExpanded)
                Show();
            else
                Hide();
        }

        /// <summary>记录当前活跃句柄集合作为泄漏对比基线（之后新建且未释放的句柄将标红为 NEW）。</summary>
        public static void MarkBaseline()
        {
            VFSDiagnosticsTracker.MarkBaseline();
            overlay?.MarkDirty();
        }

        /// <summary>清除已设置的句柄对比基线。</summary>
        public static void ClearBaseline()
        {
            VFSDiagnosticsTracker.ClearBaseline();
            overlay?.MarkDirty();
        }

        /// <summary>清空监控健康流水记录。</summary>
        public static void ClearEvents()
        {
            VFSDiagnosticsTracker.ClearEvents();
            overlay?.MarkDirty();
        }

        internal static void Shutdown()
        {
            isEnabled = false;
            isExpanded = false;
            VFSDiagnosticsTracker.SetActive(false);

            if (instance != null)
            {
                GameObject go = instance.gameObject;
                instance = null;
                overlay = null;
                if (Application.isPlaying)
                    Destroy(go);
                else
                    DestroyImmediate(go);
            }
        }

        private static void EnsureInstance()
        {
            if (instance != null || !Application.isPlaying)
                return;

            var go = new GameObject("[Nova.VFS.RuntimeMonitor]");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<VFSRuntimeMonitor>();
            overlay = go.AddComponent<VFSRuntimeMonitorOverlay>();
            overlay.enabled = true;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(instance, this))
            {
                instance = null;
                overlay = null;
            }
        }
    }

    internal sealed class VFSRuntimeMonitorOverlay : MonoBehaviour
    {
        private const int WindowId = 0x5646534D; // 'VFSM'

        // 深色现代 DevTools 调色板（Tailwind Slate + 语义高亮）
        private static readonly Color ColWindowBg = new Color(0.06f, 0.08f, 0.12f, 0.96f);
        private static readonly Color ColWindowBorder = new Color(0.18f, 0.24f, 0.34f, 1f);
        private static readonly Color ColHeaderBg = new Color(0.09f, 0.12f, 0.18f, 1f);
        private static readonly Color ColCardBg = new Color(0.10f, 0.14f, 0.21f, 0.98f);
        private static readonly Color ColCardBorder = new Color(0.17f, 0.23f, 0.33f, 1f);
        private static readonly Color ColRowEven = new Color(0.08f, 0.11f, 0.17f, 0.95f);
        private static readonly Color ColRowOdd = new Color(0.10f, 0.14f, 0.21f, 0.95f);
        private static readonly Color ColRowInset = new Color(0.07f, 0.10f, 0.15f, 1f);
        private static readonly Color ColBtnNormal = new Color(0.14f, 0.19f, 0.28f, 1f);
        private static readonly Color ColBtnHover = new Color(0.20f, 0.27f, 0.39f, 1f);
        private static readonly Color ColBtnActive = new Color(0.12f, 0.34f, 0.52f, 1f);
        private static readonly Color ColBtnBorder = new Color(0.24f, 0.32f, 0.44f, 1f);
        private static readonly Color ColInputBg = new Color(0.06f, 0.09f, 0.14f, 1f);
        private static readonly Color ColBarTrack = new Color(0.05f, 0.07f, 0.11f, 1f);

        private static readonly Color ColTextPrimary = new Color(0.90f, 0.93f, 0.97f, 1f);
        private static readonly Color ColTextSecondary = new Color(0.60f, 0.67f, 0.77f, 1f);
        private static readonly Color ColTextMuted = new Color(0.42f, 0.49f, 0.60f, 1f);

        private static readonly Color ColSky = new Color(0.22f, 0.74f, 0.97f, 1f);
        private static readonly Color ColSkyBg = new Color(0.08f, 0.20f, 0.30f, 1f);
        private static readonly Color ColEmerald = new Color(0.20f, 0.83f, 0.60f, 1f);
        private static readonly Color ColEmeraldBg = new Color(0.07f, 0.24f, 0.18f, 1f);
        private static readonly Color ColAmber = new Color(0.98f, 0.75f, 0.18f, 1f);
        private static readonly Color ColAmberBg = new Color(0.27f, 0.20f, 0.07f, 1f);
        private static readonly Color ColRose = new Color(0.98f, 0.35f, 0.46f, 1f);
        private static readonly Color ColRoseBg = new Color(0.29f, 0.10f, 0.14f, 1f);
        private static readonly Color ColViolet = new Color(0.67f, 0.55f, 0.98f, 1f);
        private static readonly Color ColVioletBg = new Color(0.18f, 0.14f, 0.30f, 1f);

        private const int DefaultRowLimit = 200;
        private const int MaxInlineHolders = 24;

        private Rect windowRect = new Rect(28f, 28f, 960f, 620f);
        private bool isResizing;
        private Vector2 resizeStartMouse;
        private Vector2 resizeStartSize;

        private int selectedTab;
        private int packageFilterMode; // 0=All, 1=Active, 2=ZeroRef, 3=Resident
        private int packageSortMode;   // 0=Size↓, 1=Ref↓, 2=Name
        private int handleSubTab;      // 0=Handles, 1=Assets
        private bool handlesOnlyNew;
        private int diskFilterMode;    // 0=All, 1=BuildIn, 2=Persistent, 3=Missing, 4=Loaded
        private int eventFilterLevel;  // 0=All, 1=Info, 2=Warn, 3=Error
        private int rowDisplayLimit = DefaultRowLimit;

        private string searchFilter = string.Empty;
        private Vector2 scrollPos;

        private VFSRuntimeSnapshot cachedSnapshot;
        private float lastSnapshotTime = -10f;
        private float lastDiskRefreshTime = -10f;
        private bool diskRefreshPending;
        private bool actionInFlight;
        private readonly HashSet<string> expandedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<VFSPackageSnapshot> filteredPackages = new List<VFSPackageSnapshot>(64);
        private readonly GUIContent measureContent = new GUIContent();

        // 托管自绘纹理集合（关闭/销毁时统一 Destroy 避免内存泄漏）
        private readonly List<Texture2D> createdTextures = new List<Texture2D>();
        private Texture2D texSolidWhite;
        private Texture2D texWindow;
        private Texture2D texHeader;
        private Texture2D texCard;
        private Texture2D texRowEven;
        private Texture2D texRowOdd;
        private Texture2D texRowInset;
        private Texture2D texBtnNormal;
        private Texture2D texBtnHover;
        private Texture2D texBtnActive;
        private Texture2D texBtnDanger;
        private Texture2D texInput;
        private Texture2D texTopPill;
        private Texture2D texTopPillHover;
        private Texture2D texPillSky;
        private Texture2D texPillEmerald;
        private Texture2D texPillAmber;
        private Texture2D texPillRose;
        private Texture2D texPillViolet;
        private Texture2D texPillNeutral;

        private bool stylesInitialized;
        private GUIStyle windowStyle;
        private GUIStyle headerBarStyle;
        private GUIStyle cardStyle;
        private GUIStyle rowEvenStyle;
        private GUIStyle rowOddStyle;
        private GUIStyle insetBoxStyle;
        private GUIStyle titleStyle;
        private GUIStyle kpiTitleStyle;
        private GUIStyle kpiValueStyle;
        private GUIStyle boldTextStyle;
        private GUIStyle normalTextStyle;
        private GUIStyle mutedTextStyle;
        private GUIStyle monoTextStyle;
        private GUIStyle buttonStyle;
        private GUIStyle buttonActiveStyle;
        private GUIStyle dangerButtonStyle;
        private GUIStyle tabStyle;
        private GUIStyle tabActiveStyle;
        private GUIStyle searchFieldStyle;
        private GUIStyle topPillStyle;
        private GUIStyle pillSkyStyle;
        private GUIStyle pillEmeraldStyle;
        private GUIStyle pillAmberStyle;
        private GUIStyle pillRoseStyle;
        private GUIStyle pillVioletStyle;
        private GUIStyle pillNeutralStyle;

        public void MarkDirty()
        {
            lastSnapshotTime = -10f;
            lastDiskRefreshTime = -10f;
        }

        private void OnDestroy()
        {
            for (int i = 0; i < createdTextures.Count; i++)
            {
                if (createdTextures[i] != null)
                    Destroy(createdTextures[i]);
            }
            createdTextures.Clear();
            stylesInitialized = false;
        }

        private void OnGUI()
        {
            if (!VFSRuntimeMonitor.IsEnabled)
                return;

            EnsureStyles();
            if (Event.current.type == EventType.Layout || cachedSnapshot == null)
                RefreshDataIfNeeded();

            if (!VFSRuntimeMonitor.IsExpanded)
            {
                DrawCollapsedTopPill();
                return;
            }

            HandleWindowResize();
            ClampRectToScreen(ref windowRect, 680f, 440f);
            windowRect = GUI.Window(WindowId, windowRect, DrawFullWindow, GUIContent.none, windowStyle);
        }

        private void DrawCollapsedTopPill()
        {
            VFSRuntimeSnapshot snap = cachedSnapshot;
            bool initialized = snap != null && snap.IsInitialized;
            int errCount = 0;
            if (snap != null)
            {
                for (int i = 0; i < snap.RecentEvents.Count; i++)
                {
                    if (snap.RecentEvents[i].Level == VFSDiagnosticEventLevel.Error)
                        errCount++;
                }
            }

            string statusDot = initialized ? "●" : "○";
            Color dotColor = !initialized
                ? ColTextMuted
                : errCount > 0
                    ? ColRose
                    : (snap.IsFallbackOffline ? ColAmber : ColEmerald);

            string summary;
            if (!initialized)
            {
                summary = errCount > 0 ? $"Nova VFS · Uninitialized ({errCount} Err)" : "Nova VFS · Uninitialized";
            }
            else if (snap.Downloads.InFlightPackageCount > 0)
            {
                summary = $"Nova VFS · {snap.Packages.Count} Pkgs · ↓ {VFSUtility.FormatBytes((ulong)Math.Max(0d, snap.Downloads.TotalSpeedBytesPerSecond))}/s";
            }
            else if (errCount > 0)
            {
                summary = $"Nova VFS · {snap.Packages.Count} Pkgs · {snap.Handles.Count} Handles · {errCount} Err";
            }
            else
            {
                summary = $"Nova VFS · {snap.Packages.Count} Pkgs · {snap.Handles.Count} Handles";
            }

            const float pillHeight = 28f;
            measureContent.text = summary;
            float measuredW = boldTextStyle.CalcSize(measureContent).x;
            float maxPillW = Mathf.Max(220f, Screen.width - 16f);
            float pillWidth = Mathf.Clamp(measuredW + 40f, 210f, Mathf.Min(460f, maxPillW));
            float x = Mathf.Max(8f, (Screen.width - pillWidth) * 0.5f);
            var pillRect = new Rect(x, 8f, pillWidth, pillHeight);

            if (GUI.Button(pillRect, GUIContent.none, topPillStyle))
                VFSRuntimeMonitor.Show();

            // 顶部细高亮线 + 状态圆点 + 文案
            DrawSolidRect(new Rect(pillRect.x + 12f, pillRect.y + 1f, pillRect.width - 24f, 2f), errCount > 0 ? ColRose : ColSky);

            Color prev = GUI.contentColor;
            GUI.contentColor = dotColor;
            GUI.Label(new Rect(pillRect.x + 11f, pillRect.y + 5f, 16f, 18f), statusDot, boldTextStyle);
            GUI.contentColor = ColTextPrimary;
            GUI.Label(new Rect(pillRect.x + 26f, pillRect.y + 5f, pillRect.width - 34f, 18f), summary, boldTextStyle);
            GUI.contentColor = prev;
        }

        private void DrawFullWindow(int id)
        {
            VFSRuntimeSnapshot snap = cachedSnapshot;
            if (snap == null)
                return;

            // 顶部 2px 天蓝色主题装饰线
            DrawSolidRect(new Rect(1f, 1f, windowRect.width - 2f, 2f), ColSky);

            DrawHeaderBar(snap);
            GUILayout.Space(6f);
            DrawKpiCards(snap);
            GUILayout.Space(6f);
            DrawTabBar(snap);
            GUILayout.Space(4f);
            DrawContextToolbar(snap);
            GUILayout.Space(4f);

            scrollPos = GUILayout.BeginScrollView(scrollPos, GUILayout.ExpandHeight(true));
            switch (selectedTab)
            {
                case 0:
                    DrawPackagesTab(snap);
                    break;
                case 1:
                    DrawHandlesAndAssetsTab(snap);
                    break;
                case 2:
                    DrawDiskTab(snap);
                    break;
                case 3:
                    DrawDownloadsTab(snap);
                    break;
                case 4:
                    DrawScenesAndLogTab(snap);
                    break;
            }
            GUILayout.EndScrollView();

            DrawFooterBar(snap);

            // 右下角缩放手柄
            Rect resizeRect = new Rect(windowRect.width - 18f, windowRect.height - 18f, 16f, 16f);
            Color prev = GUI.contentColor;
            GUI.contentColor = ColTextMuted;
            GUI.Label(resizeRect, "◢", mutedTextStyle);
            GUI.contentColor = prev;

            // 拖拽区限定在标题栏左半段与空白区，避开右侧操作按钮
            float dragWidth = Mathf.Max(120f, windowRect.width - 320f);
            GUI.DragWindow(new Rect(0f, 0f, dragWidth, 40f));
        }

        private void DrawHeaderBar(VFSRuntimeSnapshot snap)
        {
            GUILayout.BeginHorizontal(headerBarStyle, GUILayout.Height(36f));

            Color dotColor = snap.IsInitialized
                ? (snap.IsFallbackOffline ? ColAmber : ColEmerald)
                : ColTextMuted;
            Color prev = GUI.contentColor;
            GUI.contentColor = dotColor;
            GUILayout.Label("●", boldTextStyle, GUILayout.Width(14f));
            GUI.contentColor = prev;

            GUILayout.Label("NOVA VFS MONITOR", titleStyle, GUILayout.ExpandWidth(false));
            GUILayout.Space(6f);

            DrawPill(snap.BackendName, pillSkyStyle);
            DrawPill(snap.PlayMode.ToString(), snap.PlayMode == VFSPlayMode.Online ? pillVioletStyle : pillNeutralStyle);
            if (snap.IsFallbackOffline)
                DrawPill("FallbackOffline", pillAmberStyle);

            string verText = string.IsNullOrEmpty(snap.ManifestVersion)
                ? $"App {snap.AppVersion}"
                : $"App {snap.AppVersion} · Res {snap.ManifestVersion}";
            DrawPill(verText, pillNeutralStyle);

            GUILayout.FlexibleSpace();

            if (GUILayout.Button(diskRefreshPending ? "Syncing..." : "Refresh", buttonStyle, GUILayout.Width(72f), GUILayout.Height(24f)))
                TriggerManualRefresh();

            bool prevEnabled = GUI.enabled;
            GUI.enabled = snap.IsInitialized && !actionInFlight;
            if (GUILayout.Button("Unload Unused", buttonStyle, GUILayout.Width(104f), GUILayout.Height(24f)))
                UnloadAndRefreshAsync().Forget();

            if (GUILayout.Button("Clear Cache", buttonStyle, GUILayout.Width(90f), GUILayout.Height(24f)))
                ClearUnusedCacheAndRefreshAsync().Forget();
            GUI.enabled = prevEnabled;

            GUILayout.Space(4f);
            if (GUILayout.Button("×", dangerButtonStyle, GUILayout.Width(26f), GUILayout.Height(24f)))
                VFSRuntimeMonitor.Hide();

            GUILayout.EndHorizontal();
        }

        private void DrawKpiCards(VFSRuntimeSnapshot snap)
        {
            ulong loadedPkgBytes = 0UL;
            int activePkgs = 0;
            int zeroRefPkgs = 0;
            int residentPkgs = 0;
            for (int i = 0; i < snap.Packages.Count; i++)
            {
                VFSPackageSnapshot p = snap.Packages[i];
                loadedPkgBytes += p.Size;
                if (p.IsResident)
                    residentPkgs++;
                else if (p.RefCount == 0)
                    zeroRefPkgs++;
                else
                    activePkgs++;
            }

            int newHandlesCount = 0;
            for (int i = 0; i < snap.Handles.Count; i++)
            {
                if (snap.Handles[i].IsNewSinceBaseline)
                    newHandlesCount++;
            }

            float cardWidth = Mathf.Max(180f, (windowRect.width - 36f) / 3f);
            GUILayout.BeginHorizontal(GUILayout.Height(98f));

            // Card 1: 内存态 (MEMORY)
            DrawKpiCardFrame(ColEmerald, cardWidth, () =>
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("MEMORY · 内存中", kpiTitleStyle);
                GUILayout.FlexibleSpace();
                string idleLabel = snap.IdleUnloadDelaySeconds > 0f
                    ? $"IdleGC {snap.IdleUnloadDelaySeconds:0.#}s"
                    : "IdleGC Off";
                DrawPill(idleLabel, snap.IdleUnloadDelaySeconds > 0f ? pillEmeraldStyle : pillNeutralStyle);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"{snap.Packages.Count} Pkgs", kpiValueStyle, GUILayout.ExpandWidth(false));
                GUILayout.Space(6f);
                GUILayout.Label($"({VFSUtility.FormatBytes(loadedPkgBytes)} .pkg)", mutedTextStyle);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"Active {activePkgs} · Res {residentPkgs} · ZeroRef {zeroRefPkgs}", normalTextStyle);
                GUILayout.FlexibleSpace();
                string hBadge = newHandlesCount > 0
                    ? $"Handles {snap.Handles.Count} (+{newHandlesCount})"
                    : $"Handles {snap.Handles.Count}";
                DrawPill(hBadge, newHandlesCount > 0 ? pillRoseStyle : pillNeutralStyle);
                GUILayout.EndHorizontal();
            });

            GUILayout.Space(8f);

            // Card 2: 磁盘态 (DISK COVERAGE)
            VFSDiskCoverageSnapshot disk = snap.DiskCoverage;
            DrawKpiCardFrame(ColSky, cardWidth, () =>
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("DISK · 磁盘覆盖率", kpiTitleStyle);
                GUILayout.FlexibleSpace();
                if (disk.PersistentReclaimableBytes > 0)
                    DrawPill($"可清理 {VFSUtility.FormatBytes(disk.PersistentReclaimableBytes)}", pillAmberStyle);
                else
                    DrawPill($"Cache {VFSUtility.FormatBytes(disk.PersistentTotalBytes)}", pillNeutralStyle);
                GUILayout.EndHorizontal();

                if (!disk.IsComputed)
                {
                    GUILayout.Label("Scanning...", kpiValueStyle);
                    GUILayout.Label("正在后台异步统计随包与持久化目录...", mutedTextStyle);
                }
                else
                {
                    float pct = disk.LocalReadyRatio * 100f;
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"{disk.LocalReadyPackages} / {disk.TotalManifestPackages}", kpiValueStyle, GUILayout.ExpandWidth(false));
                    GUILayout.Space(6f);
                    GUILayout.Label($"{pct:0.0}% ({VFSUtility.FormatBytes(disk.LocalReadyBytes)} / {VFSUtility.FormatBytes(disk.TotalManifestBytes)})", mutedTextStyle);
                    GUILayout.EndHorizontal();

                    DrawDiskSegmentedBar(disk);
                    GUILayout.Label(
                        $"随包 {disk.BuildInPackages} ({VFSUtility.FormatBytes(disk.BuildInBytes)}) · 持久化 {disk.PersistentActivePackages} ({VFSUtility.FormatBytes(disk.PersistentActiveBytes)}) · 缺失 {disk.MissingPackages}",
                        mutedTextStyle);
                }
            });

            GUILayout.Space(8f);

            // Card 3: 下载态 (DOWNLOADS)
            VFSDownloadStateSnapshot dl = snap.Downloads;
            Color dlAccent = dl.InFlightPackageCount > 0 ? ColViolet : (dl.CanDownload ? ColSky : ColTextMuted);
            DrawKpiCardFrame(dlAccent, cardWidth, () =>
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("DOWNLOADS · 下载态", kpiTitleStyle);
                GUILayout.FlexibleSpace();
                if (!dl.CanDownload)
                    DrawPill("Offline", pillNeutralStyle);
                else
                    DrawPill(dl.SupportsRangeResume ? "HTTP 206 Range" : "HTTP 200 Stream", dl.SupportsRangeResume ? pillEmeraldStyle : pillAmberStyle);
                GUILayout.EndHorizontal();

                string speedStr = dl.TotalSpeedBytesPerSecond > 1d
                    ? $"{VFSUtility.FormatBytes((ulong)dl.TotalSpeedBytesPerSecond)}/s"
                    : (dl.InFlightPackageCount > 0 ? "Downloading..." : "Idle");
                GUILayout.BeginHorizontal();
                GUILayout.Label(speedStr, kpiValueStyle, GUILayout.ExpandWidth(false));
                GUILayout.Space(6f);
                GUILayout.Label($"Batches {dl.ActiveBatchCount} · In-Flight {dl.InFlightPackageCount}", mutedTextStyle);
                GUILayout.EndHorizontal();

                if (dl.Batches.Count > 0)
                {
                    VFSDownloadBatchSnapshot topBatch = dl.Batches[0];
                    DrawSimpleProgressBar(topBatch.Progress, topBatch.IsPaused ? ColAmber : ColViolet, 6f);
                    GUILayout.Label(
                        $"Batch #{topBatch.BatchId}: {topBatch.CompletedCount}/{topBatch.TotalCount} ({VFSUtility.FormatBytes(topBatch.DownloadedBytes)}/{VFSUtility.FormatBytes(topBatch.TotalBytes)})",
                        mutedTextStyle);
                }
                else
                {
                    GUILayout.Space(4f);
                    GUILayout.Label(dl.CanDownload ? "当前无进行中的远端下载任务" : "当前运行模式为纯离线，禁止远端下载", mutedTextStyle);
                }
            });

            GUILayout.EndHorizontal();
        }

        private void DrawTabBar(VFSRuntimeSnapshot snap)
        {
            int errCount = 0;
            for (int i = 0; i < snap.RecentEvents.Count; i++)
            {
                if (snap.RecentEvents[i].Level == VFSDiagnosticEventLevel.Error)
                    errCount++;
            }

            string logLabel = errCount > 0
                ? $"Scenes & Log ({snap.Scenes.Count} · {errCount} Err)"
                : $"Scenes & Log ({snap.Scenes.Count} · {snap.RecentEvents.Count})";

            string[] tabs =
            {
                $"Packages ({snap.Packages.Count})",
                $"Handles & Assets ({snap.Handles.Count} / {snap.Assets.Count})",
                snap.DiskCoverage.IsComputed
                    ? $"Disk ({snap.DiskCoverage.LocalReadyPackages}/{snap.DiskCoverage.TotalManifestPackages})"
                    : "Disk",
                $"Downloads ({snap.Downloads.InFlightPackageCount})",
                logLabel
            };

            GUILayout.BeginHorizontal();
            for (int i = 0; i < tabs.Length; i++)
            {
                bool active = selectedTab == i;
                if (GUILayout.Button(tabs[i], active ? tabActiveStyle : tabStyle, GUILayout.Height(28f)))
                {
                    if (selectedTab != i)
                    {
                        selectedTab = i;
                        scrollPos = Vector2.zero;
                        rowDisplayLimit = DefaultRowLimit;
                    }
                }
                if (i < tabs.Length - 1)
                    GUILayout.Space(4f);
            }
            GUILayout.EndHorizontal();
        }

        private void DrawContextToolbar(VFSRuntimeSnapshot snap)
        {
            GUILayout.BeginHorizontal(GUILayout.Height(26f));

            // 通用搜索栏
            GUILayout.Label("Search", mutedTextStyle, GUILayout.Width(46f));
            searchFilter = GUILayout.TextField(searchFilter ?? string.Empty, searchFieldStyle, GUILayout.Width(210f), GUILayout.Height(22f));
            if (!string.IsNullOrEmpty(searchFilter) && GUILayout.Button("×", buttonStyle, GUILayout.Width(22f), GUILayout.Height(22f)))
                searchFilter = string.Empty;

            GUILayout.Space(10f);

            switch (selectedTab)
            {
                case 0: // Packages filters & sort
                    packageFilterMode = DrawFilterGroup(packageFilterMode, "All", "Active", "ZeroRef", "Resident");
                    GUILayout.FlexibleSpace();
                    GUILayout.Label("Sort:", mutedTextStyle, GUILayout.Width(34f));
                    packageSortMode = DrawFilterGroup(packageSortMode, "Size ↓", "Ref ↓", "Name");
                    break;

                case 1: // Handles & Assets controls + Baseline Diff
                    handleSubTab = DrawFilterGroup(handleSubTab, $"Handles ({snap.Handles.Count})", $"Assets ({snap.Assets.Count})");
                    GUILayout.FlexibleSpace();
                    if (handleSubTab == 0)
                    {
                        if (GUILayout.Button("Mark Baseline", buttonStyle, GUILayout.Height(22f)))
                            VFSRuntimeMonitor.MarkBaseline();
                        if (snap.HasBaseline)
                        {
                            if (GUILayout.Button(handlesOnlyNew ? "Only New: ON" : "Only New", handlesOnlyNew ? buttonActiveStyle : buttonStyle, GUILayout.Height(22f)))
                                handlesOnlyNew = !handlesOnlyNew;
                            if (GUILayout.Button("Clear Baseline", buttonStyle, GUILayout.Height(22f)))
                            {
                                handlesOnlyNew = false;
                                VFSRuntimeMonitor.ClearBaseline();
                            }
                        }
                    }
                    break;

                case 2: // Disk filters
                    diskFilterMode = DrawFilterGroup(diskFilterMode, "All", "BuildIn", "Persistent", "Missing", "Loaded");
                    GUILayout.FlexibleSpace();
                    if (snap.DiskCoverage.IsComputed && snap.DiskCoverage.PersistentDownloadTempBytes > 0)
                        DrawPill($".download 断点: {VFSUtility.FormatBytes(snap.DiskCoverage.PersistentDownloadTempBytes)}", pillVioletStyle);
                    break;

                case 3: // Downloads summary
                    GUILayout.Label(
                        snap.Downloads.CanDownload
                            ? $"传输模式: {(snap.Downloads.SupportsRangeResume ? "HTTP 206 断点续传" : "HTTP 200 流式写盘")}"
                            : "离线模式（无网络下载能力）",
                        mutedTextStyle);
                    GUILayout.FlexibleSpace();
                    break;

                case 4: // Scenes & Log filters
                    eventFilterLevel = DrawFilterGroup(eventFilterLevel, "All", "Info", "Warn", "Error");
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Clear Log", buttonStyle, GUILayout.Height(22f)))
                        VFSRuntimeMonitor.ClearEvents();
                    break;
            }

            GUILayout.EndHorizontal();
        }

        // =====================================================================
        // Tab 0: Packages（含下游依赖 + 上游 HeldBy 反向持有链 + 空闲倒计时）
        // =====================================================================

        private void DrawPackagesTab(VFSRuntimeSnapshot snap)
        {
            if (snap.Packages.Count == 0)
            {
                DrawEmptyState("当前内存中没有已加载的 AssetBundle 或 RawFile 资源包。");
                return;
            }

            filteredPackages.Clear();
            for (int i = 0; i < snap.Packages.Count; i++)
            {
                VFSPackageSnapshot p = snap.Packages[i];
                if (packageFilterMode == 1 && (p.RefCount <= 0 || p.IsResident))
                    continue;
                if (packageFilterMode == 2 && (p.RefCount > 0 || p.IsResident))
                    continue;
                if (packageFilterMode == 3 && !p.IsResident)
                    continue;
                if (!MatchesFilter(p.PackageName) && !MatchesAny(p.HeldBy))
                    continue;
                filteredPackages.Add(p);
            }

            if (filteredPackages.Count == 0)
            {
                DrawEmptyState("没有匹配当前筛选条件的内存资源包。");
                return;
            }

            switch (packageSortMode)
            {
                case 0:
                    filteredPackages.Sort((a, b) => b.Size.CompareTo(a.Size));
                    break;
                case 1:
                    filteredPackages.Sort((a, b) => b.RefCount.CompareTo(a.RefCount));
                    break;
                default:
                    filteredPackages.Sort((a, b) => string.Compare(a.PackageName, b.PackageName, StringComparison.OrdinalIgnoreCase));
                    break;
            }

            int limit = Math.Min(filteredPackages.Count, rowDisplayLimit);
            for (int i = 0; i < limit; i++)
            {
                VFSPackageSnapshot pkg = filteredPackages[i];
                bool hasDetails = (pkg.Dependencies != null && pkg.Dependencies.Length > 0) ||
                                  (pkg.HeldBy != null && pkg.HeldBy.Length > 0);
                bool isExpanded = hasDetails && expandedPackages.Contains(pkg.PackageName);

                GUILayout.BeginVertical(i % 2 == 0 ? rowEvenStyle : rowOddStyle);
                GUILayout.BeginHorizontal();

                GUILayout.Label(pkg.PackageName, boldTextStyle, GUILayout.MinWidth(230f));
                DrawPill(pkg.PackageType.ToString(), pkg.PackageType == VFSPackageType.SceneBundle ? pillVioletStyle : pillNeutralStyle);
                DrawSourcePill(pkg.Source);

                if (pkg.IsResident)
                    DrawPill($"Ref:{pkg.RefCount} Resident", pillSkyStyle);
                else if (pkg.RefCount == 0)
                {
                    string zeroText = pkg.IdleUnloadRemainingSeconds >= 0f
                        ? $"ZeroRef · GC {pkg.IdleUnloadRemainingSeconds:0.0}s"
                        : $"ZeroRef · Idle {pkg.IdleSeconds:0.0}s";
                    DrawPill(zeroText, pillAmberStyle);
                }
                else
                {
                    DrawPill($"Ref:{pkg.RefCount}", pillEmeraldStyle);
                }

                GUILayout.Label(VFSUtility.FormatBytes(pkg.Size), monoTextStyle, GUILayout.Width(76f));

                int heldCount = pkg.HeldBy != null ? pkg.HeldBy.Length : 0;
                int depCount = pkg.Dependencies != null ? pkg.Dependencies.Length : 0;
                if (hasDetails)
                {
                    string btnText = isExpanded
                        ? $"▾ Held({heldCount}) / Deps({depCount})"
                        : $"▸ Held({heldCount}) / Deps({depCount})";
                    if (GUILayout.Button(btnText, buttonStyle, GUILayout.Width(164f), GUILayout.Height(20f)))
                    {
                        if (isExpanded)
                            expandedPackages.Remove(pkg.PackageName);
                        else
                            expandedPackages.Add(pkg.PackageName);
                    }
                }
                else
                {
                    GUILayout.Space(168f);
                }

                GUILayout.EndHorizontal();

                if (isExpanded)
                {
                    GUILayout.BeginVertical(insetBoxStyle);
                    if (heldCount > 0)
                    {
                        GUILayout.Label("← Held By（谁正在持有此包）:", kpiTitleStyle);
                        int showHolders = Math.Min(heldCount, MaxInlineHolders);
                        for (int h = 0; h < showHolders; h++)
                            GUILayout.Label($"    • {pkg.HeldBy[h]}", normalTextStyle);
                        if (heldCount > showHolders)
                            GUILayout.Label($"    … 还有 {heldCount - showHolders} 处持有引用（请使用搜索框精确定位）", mutedTextStyle);
                    }
                    if (depCount > 0)
                    {
                        if (heldCount > 0)
                            GUILayout.Space(3f);
                        GUILayout.Label("→ Dependencies（下游依赖包）:", kpiTitleStyle);
                        int showDeps = Math.Min(depCount, MaxInlineHolders);
                        for (int d = 0; d < showDeps; d++)
                            GUILayout.Label($"    • {pkg.Dependencies[d]}", mutedTextStyle);
                        if (depCount > showDeps)
                            GUILayout.Label($"    … 还有 {depCount - showDeps} 个下游依赖包", mutedTextStyle);
                    }
                    GUILayout.EndVertical();
                }

                GUILayout.EndVertical();
            }

            if (filteredPackages.Count > limit)
                DrawShowMoreFooter(limit, filteredPackages.Count);
        }

        // =====================================================================
        // Tab 1: Handles & Assets（Basic 轻量句柄追踪 + 基线 Diff + 资产缓存）
        // =====================================================================

        private void DrawHandlesAndAssetsTab(VFSRuntimeSnapshot snap)
        {
            if (handleSubTab == 0)
            {
                DrawHandlesList(snap);
            }
            else
            {
                DrawAssetsList(snap);
            }
        }

        private void DrawHandlesList(VFSRuntimeSnapshot snap)
        {
            if (snap.Handles.Count == 0)
            {
                DrawEmptyState("当前没有未释放的活跃 VFS 句柄（或在开启 Monitor 之前创建的句柄未被追踪）。");
                return;
            }

            int matched = 0;
            int shown = 0;
            for (int i = 0; i < snap.Handles.Count; i++)
            {
                VFSHandleSnapshot h = snap.Handles[i];
                if (handlesOnlyNew && !h.IsNewSinceBaseline)
                    continue;
                if (!MatchesFilter(h.VfsPath) && !MatchesFilter(h.PackageName) && !MatchesFilter(h.InstanceName) && !MatchesFilter(h.TargetTypeName))
                    continue;

                matched++;
                if (shown >= rowDisplayLimit)
                    continue;

                GUILayout.BeginHorizontal(shown % 2 == 0 ? rowEvenStyle : rowOddStyle);
                shown++;

                GUILayout.Label($"#{h.HandleId}", monoTextStyle, GUILayout.Width(48f));
                if (h.IsNewSinceBaseline)
                    DrawPill("NEW", pillRoseStyle);

                DrawOperationPill(h.OperationKind);
                DrawPill(h.IsAsync ? "Async" : "Sync", pillNeutralStyle);

                GUILayout.Label(h.VfsPath, boldTextStyle, GUILayout.MinWidth(210f));

                if (!string.IsNullOrEmpty(h.InstanceName))
                {
                    DrawPill(
                        h.InstanceActive ? $"GO: {h.InstanceName}" : $"GO: {h.InstanceName} [Inactive]",
                        h.InstanceActive ? pillEmeraldStyle : pillAmberStyle);
                }
                else if (!string.IsNullOrEmpty(h.TargetTypeName))
                {
                    GUILayout.Label(h.TargetTypeName, mutedTextStyle, GUILayout.Width(96f));
                }

                GUILayout.FlexibleSpace();
                GUILayout.Label($"{h.AliveSeconds:0.0}s", monoTextStyle, GUILayout.Width(54f));
                DrawStatusPill(h.Status);

                GUILayout.EndHorizontal();
            }

            if (shown == 0)
                DrawEmptyState(handlesOnlyNew ? "自基线标记以来，没有新增未释放的句柄。" : "没有匹配当前搜索条件的活跃句柄。");
            else if (matched > shown)
                DrawShowMoreFooter(shown, matched);
        }

        private void DrawAssetsList(VFSRuntimeSnapshot snap)
        {
            if (snap.Assets.Count == 0)
            {
                DrawEmptyState("当前运行时资产缓存为空。");
                return;
            }

            int matched = 0;
            int shown = 0;
            for (int i = 0; i < snap.Assets.Count; i++)
            {
                VFSAssetSnapshot asset = snap.Assets[i];
                if (!MatchesFilter(asset.VfsPath) && !MatchesFilter(asset.PackageName))
                    continue;

                matched++;
                if (shown >= rowDisplayLimit)
                    continue;

                GUILayout.BeginHorizontal(shown % 2 == 0 ? rowEvenStyle : rowOddStyle);
                shown++;

                GUILayout.Label(asset.VfsPath, boldTextStyle, GUILayout.MinWidth(240f));
                DrawPill(asset.Kind.ToString(), asset.Kind == VFSAssetKind.RawFile ? pillVioletStyle : pillNeutralStyle);
                DrawPill($"Ref:{asset.RefCount}", asset.RefCount > 0 ? pillEmeraldStyle : pillAmberStyle);
                DrawStatusPill(asset.Status);
                GUILayout.Label(asset.PackageName, mutedTextStyle, GUILayout.MinWidth(170f));
                GUILayout.EndHorizontal();
            }

            if (shown == 0)
                DrawEmptyState("没有匹配当前搜索条件的缓存资产。");
            else if (matched > shown)
                DrawShowMoreFooter(shown, matched);
        }

        // =====================================================================
        // Tab 2: Disk（清单包本地分布 + 持久化空间拆解）
        // =====================================================================

        private void DrawDiskTab(VFSRuntimeSnapshot snap)
        {
            VFSDiskCoverageSnapshot disk = snap.DiskCoverage;
            if (!disk.IsComputed)
            {
                DrawEmptyState("正在后台异步扫描磁盘目录，请稍候...");
                return;
            }

            // 顶部存储拆解摘要卡
            GUILayout.BeginHorizontal(insetBoxStyle);
            GUILayout.Label($"持久化总占用 (AssetFiles): {VFSUtility.FormatBytes(disk.PersistentTotalBytes)}", boldTextStyle);
            GUILayout.Space(14f);
            GUILayout.Label($"活跃清单包: {VFSUtility.FormatBytes(disk.PersistentActiveBytes)}", normalTextStyle);
            GUILayout.Space(14f);
            GUILayout.Label(
                $"可清理旧缓存/断点: {VFSUtility.FormatBytes(disk.PersistentReclaimableBytes)} ({disk.PersistentReclaimableFileCount} 文件)",
                disk.PersistentReclaimableBytes > 0 ? boldTextStyle : mutedTextStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            if (disk.Packages.Count == 0)
            {
                DrawEmptyState("当前后端清单不含独立 .pkg 包（例如 EditorAssetDatabase 模拟模式）。");
                return;
            }

            int matched = 0;
            int shown = 0;
            for (int i = 0; i < disk.Packages.Count; i++)
            {
                VFSDiskPackageItem item = disk.Packages[i];
                if (diskFilterMode == 1 && item.Location != VFSPackageDiskLocation.BuildIn)
                    continue;
                if (diskFilterMode == 2 && item.Location != VFSPackageDiskLocation.Persistent)
                    continue;
                if (diskFilterMode == 3 && item.Location != VFSPackageDiskLocation.Missing)
                    continue;
                if (diskFilterMode == 4 && !item.IsLoadedInMemory)
                    continue;
                if (!MatchesFilter(item.PackageName) && !MatchesFilter(item.FileName))
                    continue;

                matched++;
                if (shown >= rowDisplayLimit)
                    continue;

                GUILayout.BeginHorizontal(shown % 2 == 0 ? rowEvenStyle : rowOddStyle);
                shown++;

                GUILayout.Label(item.PackageName, boldTextStyle, GUILayout.MinWidth(240f));
                DrawPill(item.PackageType.ToString(), pillNeutralStyle);

                switch (item.Location)
                {
                    case VFSPackageDiskLocation.Persistent:
                        DrawPill("Persistent", pillEmeraldStyle);
                        break;
                    case VFSPackageDiskLocation.BuildIn:
                        DrawPill("BuildIn", pillSkyStyle);
                        break;
                    default:
                        DrawPill("Missing", pillRoseStyle);
                        break;
                }

                if (item.IsLoadedInMemory)
                    DrawPill("In Memory", pillVioletStyle);
                if (item.IsResident)
                    DrawPill("Resident", pillSkyStyle);

                GUILayout.FlexibleSpace();
                GUILayout.Label(VFSUtility.FormatBytes(item.Size), monoTextStyle, GUILayout.Width(80f));
                GUILayout.EndHorizontal();
            }

            if (shown == 0)
                DrawEmptyState("没有匹配当前筛选条件的磁盘资源包。");
            else if (matched > shown)
                DrawShowMoreFooter(shown, matched);
        }

        // =====================================================================
        // Tab 3: Downloads（活跃批次 + 在途单包进度 + 策略 X 消费者数）
        // =====================================================================

        private void DrawDownloadsTab(VFSRuntimeSnapshot snap)
        {
            VFSDownloadStateSnapshot dl = snap.Downloads;
            if (dl.Batches.Count == 0 && dl.InFlightPackages.Count == 0)
            {
                DrawEmptyState(dl.CanDownload
                    ? "当前没有活跃的下载批次或在途资源包下载任务。"
                    : "当前运行模式为纯离线，未开启远端下载。");
                return;
            }

            if (dl.Batches.Count > 0)
            {
                GUILayout.Label($"ACTIVE BATCHES ({dl.Batches.Count})", kpiTitleStyle);
                GUILayout.Space(2f);
                for (int i = 0; i < dl.Batches.Count; i++)
                {
                    VFSDownloadBatchSnapshot b = dl.Batches[i];
                    GUILayout.BeginVertical(rowOddStyle);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"Batch #{b.BatchId}", boldTextStyle, GUILayout.Width(90f));
                    DrawPill(b.IsPaused ? "Paused" : b.Status.ToString(), b.IsPaused ? pillAmberStyle : pillVioletStyle);
                    GUILayout.Label($"{b.CompletedCount} / {b.TotalCount} Pkgs", normalTextStyle, GUILayout.Width(110f));
                    GUILayout.Label($"{VFSUtility.FormatBytes(b.DownloadedBytes)} / {VFSUtility.FormatBytes(b.TotalBytes)}", monoTextStyle, GUILayout.Width(170f));
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"{VFSUtility.FormatBytes((ulong)Math.Max(0d, b.SpeedBytesPerSecond))}/s", boldTextStyle, GUILayout.Width(96f));
                    GUILayout.Label($"{b.Progress * 100f:0.0}%", monoTextStyle, GUILayout.Width(52f));
                    GUILayout.EndHorizontal();

                    GUILayout.Space(3f);
                    DrawSimpleProgressBar(b.Progress, b.IsPaused ? ColAmber : ColViolet, 8f);
                    GUILayout.EndVertical();
                }
                GUILayout.Space(8f);
            }

            if (dl.InFlightPackages.Count > 0)
            {
                GUILayout.Label($"IN-FLIGHT PACKAGES ({dl.InFlightPackages.Count})", kpiTitleStyle);
                GUILayout.Space(2f);
                for (int i = 0; i < dl.InFlightPackages.Count; i++)
                {
                    VFSDownloadPackageSnapshot p = dl.InFlightPackages[i];
                    if (!MatchesFilter(p.PackageName) && !MatchesFilter(p.FileName))
                        continue;

                    GUILayout.BeginVertical(i % 2 == 0 ? rowEvenStyle : rowOddStyle);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(p.PackageName, boldTextStyle, GUILayout.MinWidth(220f));
                    DrawPill(p.SupportsRangeResume ? "Range 206" : "Stream 200", p.SupportsRangeResume ? pillEmeraldStyle : pillAmberStyle);
                    DrawPill($"Consumers ×{p.ConsumerCount}", pillSkyStyle);
                    if (p.IsCanceling)
                        DrawPill("Canceling", pillRoseStyle);

                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"{VFSUtility.FormatBytes(p.DownloadedBytes)} / {VFSUtility.FormatBytes(p.TotalBytes)}", monoTextStyle, GUILayout.Width(160f));
                    GUILayout.Label($"{p.Progress * 100f:0.0}%", monoTextStyle, GUILayout.Width(50f));
                    GUILayout.EndHorizontal();

                    GUILayout.Space(2f);
                    DrawSimpleProgressBar(p.Progress, p.IsCanceling ? ColRose : ColSky, 5f);
                    GUILayout.EndVertical();
                }
            }
        }

        // =====================================================================
        // Tab 4: Scenes & Log（活跃场景 + 健康事件流水）
        // =====================================================================

        private void DrawScenesAndLogTab(VFSRuntimeSnapshot snap)
        {
            GUILayout.Label($"ACTIVE SCENES ({snap.Scenes.Count})", kpiTitleStyle);
            if (snap.Scenes.Count == 0)
            {
                GUILayout.BeginVertical(insetBoxStyle);
                GUILayout.Label("当前无 VFS 托管的活跃场景。", mutedTextStyle);
                GUILayout.EndVertical();
            }
            else
            {
                for (int i = 0; i < snap.Scenes.Count; i++)
                {
                    VFSSceneSnapshot scene = snap.Scenes[i];
                    if (!MatchesFilter(scene.VfsPath) && !MatchesFilter(scene.SceneName))
                        continue;

                    GUILayout.BeginHorizontal(i % 2 == 0 ? rowEvenStyle : rowOddStyle);
                    GUILayout.Label(scene.VfsPath, boldTextStyle, GUILayout.MinWidth(220f));
                    GUILayout.Label(scene.SceneName, normalTextStyle, GUILayout.Width(150f));
                    DrawStatusPill(scene.Status);
                    GUILayout.FlexibleSpace();
                    GUILayout.Label(scene.PackageName, mutedTextStyle);
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.Space(10f);
            GUILayout.Label($"HEALTH & DIAGNOSTIC LOG ({snap.RecentEvents.Count})", kpiTitleStyle);

            if (snap.RecentEvents.Count == 0)
            {
                DrawEmptyState("暂无健康事件流水记录。");
                return;
            }

            int shown = 0;
            for (int i = 0; i < snap.RecentEvents.Count; i++)
            {
                VFSDiagnosticEvent ev = snap.RecentEvents[i];
                if (eventFilterLevel == 1 && ev.Level != VFSDiagnosticEventLevel.Info)
                    continue;
                if (eventFilterLevel == 2 && ev.Level != VFSDiagnosticEventLevel.Warning)
                    continue;
                if (eventFilterLevel == 3 && ev.Level != VFSDiagnosticEventLevel.Error)
                    continue;
                if (!MatchesFilter(ev.Message) && !MatchesFilter(ev.Category))
                    continue;

                GUILayout.BeginHorizontal(shown % 2 == 0 ? rowEvenStyle : rowOddStyle);
                shown++;

                GUILayout.Label(ev.TimestampLocal, monoTextStyle, GUILayout.Width(82f));
                switch (ev.Level)
                {
                    case VFSDiagnosticEventLevel.Error:
                        DrawPill("ERROR", pillRoseStyle);
                        break;
                    case VFSDiagnosticEventLevel.Warning:
                        DrawPill("WARN", pillAmberStyle);
                        break;
                    default:
                        DrawPill("INFO", pillSkyStyle);
                        break;
                }
                DrawPill(ev.Category, pillNeutralStyle);
                GUILayout.Label(ev.Message, normalTextStyle);
                GUILayout.EndHorizontal();
            }

            if (shown == 0)
                DrawEmptyState("没有匹配当前筛选条件的事件日志。");
        }

        private void DrawFooterBar(VFSRuntimeSnapshot snap)
        {
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal(GUILayout.Height(18f));
            GUILayout.Label(
                $"Platform: {VFSPaths.CurrentPlatform}  |  Baseline: {(snap.HasBaseline ? "Active" : "None")}  |  Drag header to move · Drag bottom-right corner to resize",
                mutedTextStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        // =====================================================================
        // 自绘组件辅助方法
        // =====================================================================

        private void DrawKpiCardFrame(Color accentColor, float width, Action drawContent)
        {
            GUILayout.BeginVertical(cardStyle, GUILayout.Width(width), GUILayout.ExpandHeight(true));
            drawContent?.Invoke();
            GUILayout.EndVertical();

            // 在卡片左侧绘制 3px 主题竖条
            if (Event.current.type == EventType.Repaint)
            {
                Rect cardRect = GUILayoutUtility.GetLastRect();
                DrawSolidRect(new Rect(cardRect.x + 1f, cardRect.y + 6f, 3f, Mathf.Max(0f, cardRect.height - 12f)), accentColor);
            }
        }

        private void DrawShowMoreFooter(int shownCount, int totalCount)
        {
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUILayout.Label($"已显示 {shownCount} / {totalCount} 项", mutedTextStyle);
            GUILayout.Space(8f);
            if (GUILayout.Button($"Show More (+{DefaultRowLimit})", buttonStyle, GUILayout.Height(22f)))
                rowDisplayLimit += DefaultRowLimit;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void DrawDiskSegmentedBar(VFSDiskCoverageSnapshot disk)
        {
            Rect barRect = GUILayoutUtility.GetRect(10f, 8f, GUILayout.ExpandWidth(true));
            DrawSolidRect(barRect, ColBarTrack);
            if (disk.TotalManifestPackages <= 0)
                return;

            float total = disk.TotalManifestPackages;
            float buildInW = barRect.width * (disk.BuildInPackages / total);
            float persistentW = barRect.width * (disk.PersistentActivePackages / total);

            if (buildInW > 0.5f)
                DrawSolidRect(new Rect(barRect.x, barRect.y, buildInW, barRect.height), ColSky);
            if (persistentW > 0.5f)
                DrawSolidRect(new Rect(barRect.x + buildInW, barRect.y, persistentW, barRect.height), ColEmerald);
        }

        private void DrawSimpleProgressBar(float progress, Color fillColor, float height)
        {
            Rect barRect = GUILayoutUtility.GetRect(10f, height, GUILayout.ExpandWidth(true));
            DrawSolidRect(barRect, ColBarTrack);
            float clamped = Mathf.Clamp01(progress);
            if (clamped > 0.001f)
                DrawSolidRect(new Rect(barRect.x, barRect.y, barRect.width * clamped, barRect.height), fillColor);
        }

        private void DrawSolidRect(Rect rect, Color color)
        {
            if (texSolidWhite == null || Event.current.type != EventType.Repaint)
                return;
            Color prev = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, texSolidWhite);
            GUI.color = prev;
        }

        private void DrawPill(string text, GUIStyle style)
        {
            GUILayout.Label(text, style, GUILayout.ExpandWidth(false));
        }

        private void DrawSourcePill(VFSPackageSource source)
        {
            switch (source)
            {
                case VFSPackageSource.Persistent:
                    DrawPill("Persistent", pillEmeraldStyle);
                    break;
                case VFSPackageSource.BuildIn:
                    DrawPill("BuildIn", pillSkyStyle);
                    break;
                case VFSPackageSource.Editor:
                    DrawPill("Editor", pillVioletStyle);
                    break;
                default:
                    DrawPill("Unknown", pillNeutralStyle);
                    break;
            }
        }

        private void DrawOperationPill(VFSHandleOperationKind kind)
        {
            switch (kind)
            {
                case VFSHandleOperationKind.Instantiate:
                    DrawPill("Instantiate", pillEmeraldStyle);
                    break;
                case VFSHandleOperationKind.CloneSelfHeal:
                    DrawPill("CloneSelfHeal", pillAmberStyle);
                    break;
                case VFSHandleOperationKind.LoadRawFile:
                    DrawPill("RawFile", pillVioletStyle);
                    break;
                case VFSHandleOperationKind.LoadSubAsset:
                case VFSHandleOperationKind.LoadAllSubAssets:
                    DrawPill(kind == VFSHandleOperationKind.LoadSubAsset ? "SubAsset" : "AllSubAssets", pillSkyStyle);
                    break;
                default:
                    DrawPill("LoadAsset", pillSkyStyle);
                    break;
            }
        }

        private void DrawStatusPill(VFSStatus status)
        {
            switch (status)
            {
                case VFSStatus.Succeed:
                    DrawPill("Succeed", pillEmeraldStyle);
                    break;
                case VFSStatus.Loading:
                    DrawPill("Loading", pillSkyStyle);
                    break;
                case VFSStatus.Failed:
                    DrawPill("Failed", pillRoseStyle);
                    break;
                case VFSStatus.Canceled:
                    DrawPill("Canceled", pillAmberStyle);
                    break;
                default:
                    DrawPill(status.ToString(), pillNeutralStyle);
                    break;
            }
        }

        private int DrawFilterGroup(int current, params string[] labels)
        {
            int next = current;
            for (int i = 0; i < labels.Length; i++)
            {
                if (GUILayout.Button(labels[i], current == i ? buttonActiveStyle : buttonStyle, GUILayout.Height(22f)))
                    next = i;
            }
            return next;
        }

        private void DrawEmptyState(string message)
        {
            GUILayout.Space(20f);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUILayout.Label(message, mutedTextStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        // =====================================================================
        // 异步数据刷新与窗口交互
        // =====================================================================

        private void RefreshDataIfNeeded()
        {
            float now = Time.realtimeSinceStartup;
            float snapshotInterval = VFSRuntimeMonitor.IsExpanded ? 0.2f : 0.5f;
            if (cachedSnapshot == null || now - lastSnapshotTime >= snapshotInterval)
            {
                cachedSnapshot = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                lastSnapshotTime = now;
            }

            // 磁盘覆盖率改为后台异步刷新，绝不阻塞主线程
            if (VFSRuntimeMonitor.IsExpanded &&
                cachedSnapshot != null &&
                cachedSnapshot.IsInitialized &&
                !diskRefreshPending &&
                (!cachedSnapshot.DiskCoverage.IsComputed || now - lastDiskRefreshTime >= 5.0f))
            {
                RefreshDiskCoverageBackgroundAsync().Forget();
            }
        }

        private void TriggerManualRefresh()
        {
            MarkDirty();
            if (VirtualFileSystem.IsInitialized && !diskRefreshPending)
                RefreshDiskCoverageBackgroundAsync().Forget();
        }

        private async UniTaskVoid RefreshDiskCoverageBackgroundAsync()
        {
            diskRefreshPending = true;
            try
            {
                await VirtualFileSystem.RefreshDiskCoverageAsync();
                if (this == null || !VFSRuntimeMonitor.IsEnabled)
                    return;
                lastDiskRefreshTime = Time.realtimeSinceStartup;
                lastSnapshotTime = -10f;
            }
            catch
            {
            }
            finally
            {
                diskRefreshPending = false;
            }
        }

        private async UniTaskVoid UnloadAndRefreshAsync()
        {
            if (actionInFlight || !VirtualFileSystem.IsInitialized)
                return;

            actionInFlight = true;
            try
            {
                await VirtualFileSystem.UnloadUnusedAsync(unloadUnityUnusedAssets: true);
                if (this != null && VFSRuntimeMonitor.IsEnabled)
                    TriggerManualRefresh();
            }
            catch
            {
            }
            finally
            {
                actionInFlight = false;
            }
        }

        private async UniTaskVoid ClearUnusedCacheAndRefreshAsync()
        {
            if (actionInFlight || !VirtualFileSystem.IsInitialized)
                return;

            actionInFlight = true;
            try
            {
                await VirtualFileSystem.ClearUnusedCacheAsync();
                if (this != null && VFSRuntimeMonitor.IsEnabled)
                    TriggerManualRefresh();
            }
            catch
            {
            }
            finally
            {
                actionInFlight = false;
            }
        }

        private void HandleWindowResize()
        {
            Event e = Event.current;
            if (e == null)
                return;

            Rect globalGrip = new Rect(windowRect.xMax - 20f, windowRect.yMax - 20f, 20f, 20f);
            if (e.type == EventType.MouseDown && e.button == 0 && globalGrip.Contains(e.mousePosition))
            {
                isResizing = true;
                resizeStartMouse = e.mousePosition;
                resizeStartSize = new Vector2(windowRect.width, windowRect.height);
                e.Use();
            }
            else if (isResizing && e.type == EventType.MouseDrag)
            {
                Vector2 delta = e.mousePosition - resizeStartMouse;
                windowRect.width = Mathf.Clamp(resizeStartSize.x + delta.x, 680f, Math.Max(680f, Screen.width - 16f));
                windowRect.height = Mathf.Clamp(resizeStartSize.y + delta.y, 440f, Math.Max(440f, Screen.height - 16f));
                e.Use();
            }
            else if (isResizing && (e.type == EventType.MouseUp || e.rawType == EventType.MouseUp))
            {
                isResizing = false;
            }
        }

        private bool MatchesFilter(string text)
        {
            if (string.IsNullOrWhiteSpace(searchFilter))
                return true;
            return !string.IsNullOrEmpty(text) && text.IndexOf(searchFilter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool MatchesAny(string[] texts)
        {
            if (string.IsNullOrWhiteSpace(searchFilter))
                return true;
            if (texts == null || texts.Length == 0)
                return false;
            for (int i = 0; i < texts.Length; i++)
            {
                if (MatchesFilter(texts[i]))
                    return true;
            }
            return false;
        }

        // =====================================================================
        // 纯代码 9-Slice 圆角纹理与深色主题样式初始化
        // =====================================================================

        private void EnsureStyles()
        {
            if (stylesInitialized)
                return;
            stylesInitialized = true;

            texSolidWhite = CreateSolidTexture(Color.white);
            texWindow = CreateRoundedTexture(16, ColWindowBg, ColWindowBorder, 5);
            texHeader = CreateRoundedTexture(16, ColHeaderBg, ColCardBorder, 4);
            texCard = CreateRoundedTexture(16, ColCardBg, ColCardBorder, 5);
            texRowEven = CreateRoundedTexture(12, ColRowEven, new Color(0.13f, 0.17f, 0.25f, 0.55f), 3);
            texRowOdd = CreateRoundedTexture(12, ColRowOdd, new Color(0.15f, 0.20f, 0.29f, 0.65f), 3);
            texRowInset = CreateRoundedTexture(12, ColRowInset, ColCardBorder, 4);
            texBtnNormal = CreateRoundedTexture(12, ColBtnNormal, ColBtnBorder, 4);
            texBtnHover = CreateRoundedTexture(12, ColBtnHover, ColSky, 4);
            texBtnActive = CreateRoundedTexture(12, ColBtnActive, ColSky, 4);
            texBtnDanger = CreateRoundedTexture(12, ColRoseBg, ColRose, 4);
            texInput = CreateRoundedTexture(12, ColInputBg, ColBtnBorder, 4);
            texTopPill = CreateRoundedTexture(16, new Color(0.08f, 0.11f, 0.17f, 0.94f), ColWindowBorder, 6);
            texTopPillHover = CreateRoundedTexture(16, new Color(0.12f, 0.17f, 0.26f, 0.98f), ColSky, 6);

            texPillSky = CreateRoundedTexture(12, ColSkyBg, new Color(ColSky.r, ColSky.g, ColSky.b, 0.45f), 4);
            texPillEmerald = CreateRoundedTexture(12, ColEmeraldBg, new Color(ColEmerald.r, ColEmerald.g, ColEmerald.b, 0.45f), 4);
            texPillAmber = CreateRoundedTexture(12, ColAmberBg, new Color(ColAmber.r, ColAmber.g, ColAmber.b, 0.45f), 4);
            texPillRose = CreateRoundedTexture(12, ColRoseBg, new Color(ColRose.r, ColRose.g, ColRose.b, 0.55f), 4);
            texPillViolet = CreateRoundedTexture(12, ColVioletBg, new Color(ColViolet.r, ColViolet.g, ColViolet.b, 0.45f), 4);
            texPillNeutral = CreateRoundedTexture(12, new Color(0.14f, 0.18f, 0.26f, 1f), new Color(0.24f, 0.30f, 0.41f, 0.8f), 4);

            windowStyle = new GUIStyle
            {
                normal = { background = texWindow, textColor = ColTextPrimary },
                border = new RectOffset(6, 6, 6, 6),
                padding = new RectOffset(10, 10, 8, 8)
            };

            headerBarStyle = new GUIStyle
            {
                normal = { background = texHeader, textColor = ColTextPrimary },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(10, 8, 5, 5),
                alignment = TextAnchor.MiddleLeft
            };

            cardStyle = new GUIStyle
            {
                normal = { background = texCard, textColor = ColTextPrimary },
                border = new RectOffset(6, 6, 6, 6),
                padding = new RectOffset(12, 10, 7, 7)
            };

            rowEvenStyle = new GUIStyle
            {
                normal = { background = texRowEven, textColor = ColTextPrimary },
                border = new RectOffset(4, 4, 4, 4),
                padding = new RectOffset(8, 8, 4, 4),
                margin = new RectOffset(0, 0, 1, 1)
            };

            rowOddStyle = new GUIStyle
            {
                normal = { background = texRowOdd, textColor = ColTextPrimary },
                border = new RectOffset(4, 4, 4, 4),
                padding = new RectOffset(8, 8, 4, 4),
                margin = new RectOffset(0, 0, 1, 1)
            };

            insetBoxStyle = new GUIStyle
            {
                normal = { background = texRowInset, textColor = ColTextSecondary },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(10, 10, 6, 6),
                margin = new RectOffset(4, 4, 4, 2)
            };

            titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = ColTextPrimary },
                alignment = TextAnchor.MiddleLeft
            };

            kpiTitleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                normal = { textColor = ColTextSecondary },
                margin = new RectOffset(0, 0, 0, 2)
            };

            kpiValueStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                normal = { textColor = ColTextPrimary },
                margin = new RectOffset(0, 0, 0, 2)
            };

            boldTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                normal = { textColor = ColTextPrimary },
                alignment = TextAnchor.MiddleLeft
            };

            normalTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                normal = { textColor = ColTextSecondary },
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true
            };

            mutedTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                normal = { textColor = ColTextMuted },
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip
            };

            monoTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                normal = { textColor = ColTextSecondary },
                alignment = TextAnchor.MiddleRight
            };

            buttonStyle = new GUIStyle
            {
                normal = { background = texBtnNormal, textColor = ColTextPrimary },
                hover = { background = texBtnHover, textColor = Color.white },
                active = { background = texBtnActive, textColor = Color.white },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(8, 8, 2, 2),
                margin = new RectOffset(2, 2, 1, 1),
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };

            buttonActiveStyle = new GUIStyle(buttonStyle)
            {
                normal = { background = texBtnActive, textColor = Color.white },
                hover = { background = texBtnActive, textColor = Color.white }
            };

            dangerButtonStyle = new GUIStyle(buttonStyle)
            {
                normal = { background = texBtnNormal, textColor = ColTextSecondary },
                hover = { background = texBtnDanger, textColor = ColRose },
                active = { background = texBtnDanger, textColor = Color.white }
            };

            tabStyle = new GUIStyle(buttonStyle)
            {
                fontSize = 11,
                normal = { background = texHeader, textColor = ColTextSecondary },
                hover = { background = texBtnHover, textColor = ColTextPrimary }
            };

            tabActiveStyle = new GUIStyle(tabStyle)
            {
                normal = { background = texBtnActive, textColor = Color.white },
                hover = { background = texBtnActive, textColor = Color.white }
            };

            searchFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                normal = { background = texInput, textColor = ColTextPrimary },
                focused = { background = texInput, textColor = Color.white },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(8, 8, 3, 3),
                fontSize = 11
            };

            topPillStyle = new GUIStyle
            {
                normal = { background = texTopPill, textColor = ColTextPrimary },
                hover = { background = texTopPillHover, textColor = Color.white },
                active = { background = texBtnActive, textColor = Color.white },
                border = new RectOffset(7, 7, 7, 7)
            };

            pillSkyStyle = CreatePillStyle(texPillSky, ColSky);
            pillEmeraldStyle = CreatePillStyle(texPillEmerald, ColEmerald);
            pillAmberStyle = CreatePillStyle(texPillAmber, ColAmber);
            pillRoseStyle = CreatePillStyle(texPillRose, ColRose);
            pillVioletStyle = CreatePillStyle(texPillViolet, ColViolet);
            pillNeutralStyle = CreatePillStyle(texPillNeutral, ColTextSecondary);
        }

        private GUIStyle CreatePillStyle(Texture2D bg, Color textColor)
        {
            return new GUIStyle
            {
                normal = { background = bg, textColor = textColor },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(7, 7, 2, 2),
                margin = new RectOffset(2, 2, 1, 1),
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
        }

        private Texture2D CreateSolidTexture(Color color)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point
            };
            Color[] pixels = { color, color, color, color };
            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            createdTextures.Add(tex);
            return tex;
        }

        private Texture2D CreateRoundedTexture(int size, Color fill, Color border, int radius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            var pixels = new Color[size * size];
            float r = Mathf.Max(1f, radius);
            float maxCoord = size - 1f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x < r ? (r - x) : (x > maxCoord - r ? (x - (maxCoord - r)) : 0f);
                    float dy = y < r ? (r - y) : (y > maxCoord - r ? (y - (maxCoord - r)) : 0f);
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);

                    Color c;
                    if (dist > r + 0.5f)
                    {
                        c = Color.clear;
                    }
                    else if (dist > r - 1.1f || x == 0 || y == 0 || x == size - 1 || y == size - 1)
                    {
                        float aa = dist > r - 0.5f ? Mathf.Clamp01(r + 0.5f - dist) : 1f;
                        c = new Color(border.r, border.g, border.b, border.a * aa);
                    }
                    else
                    {
                        c = fill;
                    }

                    pixels[y * size + x] = c;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            createdTextures.Add(tex);
            return tex;
        }

        private static void ClampRectToScreen(ref Rect rect, float minW, float minH)
        {
            float availW = Mathf.Max(320f, Screen.width - 16f);
            float availH = Mathf.Max(260f, Screen.height - 16f);
            float effectiveMinW = Mathf.Min(minW, availW);
            float effectiveMinH = Mathf.Min(minH, availH);
            rect.width = Mathf.Clamp(rect.width, effectiveMinW, availW);
            rect.height = Mathf.Clamp(rect.height, effectiveMinH, availH);
            rect.x = Mathf.Clamp(rect.x, 4f, Mathf.Max(4f, Screen.width - rect.width - 4f));
            rect.y = Mathf.Clamp(rect.y, 4f, Mathf.Max(4f, Screen.height - rect.height - 4f));
        }
    }
}
