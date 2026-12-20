using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 游戏内运行时监控面板（纯 Runtime IMGUI，零 UGUI/Prefab/资源依赖，真机与 Editor GameView 表现完全一致）。
    /// - 默认通过 VFSInitOptions.EnableRuntimeMonitor 控制是否启用快捷键（默认 false 防止正式包误触发）；
    /// - 隐藏时禁用渲染组件（零 OnGUI 开销、零 GC）；
    /// - 支持默认 F9 快捷键或代码调用 VFSRuntimeMonitor.Show() / Hide() / Toggle()。
    /// </summary>
    public sealed class VFSRuntimeMonitor : MonoBehaviour
    {
        private static VFSRuntimeMonitor instance;
        private static VFSRuntimeMonitorOverlay overlay;
        private static bool hotkeyEnabled;
        private static KeyCode toggleKey = KeyCode.F9;

        public static bool IsEnabled => hotkeyEnabled || (overlay != null && overlay.enabled);
        public static bool IsVisible => overlay != null && overlay.enabled;
        public static KeyCode ToggleKey => toggleKey;

        internal static void Configure(bool enableMonitor, KeyCode key)
        {
            hotkeyEnabled = enableMonitor;
            toggleKey = key;

            if (!enableMonitor)
            {
                Shutdown();
                return;
            }

            EnsureInstance();
        }

        public static void SetToggleKey(KeyCode key)
        {
            toggleKey = key;
        }

        public static void Show()
        {
            if (!Application.isPlaying)
                return;

            EnsureInstance();
            if (overlay != null)
            {
                overlay.enabled = true;
                overlay.MarkDirty();
            }
        }

        public static void Hide()
        {
            if (overlay != null)
                overlay.enabled = false;
        }

        public static void Toggle()
        {
            if (IsVisible)
                Hide();
            else
                Show();
        }

        internal static void Shutdown()
        {
            hotkeyEnabled = false;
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
            overlay.enabled = false; // 隐藏态彻底关闭 OnGUI 回调，零开销
        }

        private void Update()
        {
            if (!hotkeyEnabled || toggleKey == KeyCode.None)
                return;

            if (Input.GetKeyDown(toggleKey))
                Toggle();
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

        private Rect windowRect = new Rect(24f, 24f, 760f, 480f);
        private int selectedTab;
        private string searchFilter = string.Empty;
        private Vector2 scrollPos;

        private VFSRuntimeSnapshot cachedSnapshot;
        private ulong cachedPersistentBytes;
        private float lastSnapshotTime = -10f;
        private float lastCacheSizeTime = -10f;
        private readonly HashSet<string> expandedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private GUIStyle boxStyle;
        private GUIStyle headerStyle;
        private GUIStyle boldLabelStyle;
        private GUIStyle miniLabelStyle;
        private GUIStyle rowStyle;

        public void MarkDirty()
        {
            lastSnapshotTime = -10f;
            lastCacheSizeTime = -10f;
        }

        private void OnGUI()
        {
            EnsureStyles();
            RefreshDataIfNeeded();

            ClampRectToScreen(ref windowRect, 480f, 320f);

            string keyHint = VFSRuntimeMonitor.ToggleKey != KeyCode.None ? $" [{VFSRuntimeMonitor.ToggleKey}]" : string.Empty;
            windowRect = GUI.Window(WindowId, windowRect, DrawFullWindow, $"Nova VFS Runtime Monitor{keyHint}");
        }

        private void DrawFullWindow(int id)
        {
            VFSRuntimeSnapshot snap = cachedSnapshot;
            if (snap == null)
                return;

            // 顶部工具条
            GUILayout.BeginHorizontal();
            selectedTab = GUILayout.Toolbar(selectedTab, new[]
            {
                $"Packages ({snap.Packages.Count})",
                $"Assets ({snap.Assets.Count})",
                $"Scenes ({snap.Scenes.Count})"
            });

            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Refresh", GUILayout.Width(64f)))
                MarkDirty();
            if (GUILayout.Button("UnloadUnused", GUILayout.Width(100f)) && snap.IsInitialized)
                UnloadAndRefreshAsync().Forget();
            if (GUILayout.Button("ClearUnusedCache", GUILayout.Width(122f)) && snap.IsInitialized)
                ClearUnusedCacheAndRefreshAsync().Forget();
            if (GUILayout.Button("X", GUILayout.Width(24f)))
                VFSRuntimeMonitor.Hide();
            GUILayout.EndHorizontal();

            // 概览区
            ulong totalLoadedPkgBytes = 0UL;
            int zeroRefCount = 0;
            int residentCount = 0;
            for (int i = 0; i < snap.Packages.Count; i++)
            {
                VFSPackageSnapshot p = snap.Packages[i];
                totalLoadedPkgBytes += p.Size;
                if (p.IsResident)
                    residentCount++;
                else if (p.RefCount == 0)
                    zeroRefCount++;
            }

            GUILayout.BeginVertical(boxStyle);
            string fallbackTag = VirtualFileSystem.IsFallbackOffline ? " [FallbackOffline]" : string.Empty;
            string ver = string.IsNullOrEmpty(snap.ManifestVersion) ? "-" : snap.ManifestVersion;
            GUILayout.Label(
                $"Status: {(snap.IsInitialized ? "Initialized" : "Uninitialized")}  |  Backend: {snap.BackendName}  |  Mode: {snap.PlayMode}{fallbackTag}  |  Platform: {VFSPaths.CurrentPlatform}  |  Version: {ver}",
                headerStyle);
            GUILayout.Label(
                $"Loaded Pkgs: {snap.Packages.Count} (Resident: {residentCount}, ZeroRef: {zeroRefCount}, DiskSize: {VFSUtility.FormatBytes(totalLoadedPkgBytes)})  |  Persistent Cache: {VFSUtility.FormatBytes(cachedPersistentBytes)}  |  Assets: {snap.Assets.Count}  |  Scenes: {snap.Scenes.Count}",
                miniLabelStyle);
            GUILayout.EndVertical();

            // 搜索栏
            GUILayout.BeginHorizontal();
            GUILayout.Label("Filter:", GUILayout.Width(42f));
            searchFilter = GUILayout.TextField(searchFilter ?? string.Empty);
            if (!string.IsNullOrEmpty(searchFilter) && GUILayout.Button("Clear", GUILayout.Width(48f)))
                searchFilter = string.Empty;
            GUILayout.EndHorizontal();

            // 内容区
            scrollPos = GUILayout.BeginScrollView(scrollPos);
            switch (selectedTab)
            {
                case 0:
                    DrawPackages(snap);
                    break;
                case 1:
                    DrawAssets(snap);
                    break;
                case 2:
                    DrawScenes(snap);
                    break;
            }
            GUILayout.EndScrollView();

            GUI.DragWindow(new Rect(0f, 0f, windowRect.width, 22f));
        }

        private void DrawPackages(VFSRuntimeSnapshot snap)
        {
            if (snap.Packages.Count == 0)
            {
                GUILayout.Label("No loaded AssetBundle / RawFile packages.", miniLabelStyle);
                return;
            }

            for (int i = 0; i < snap.Packages.Count; i++)
            {
                VFSPackageSnapshot pkg = snap.Packages[i];
                if (!MatchesFilter(pkg.PackageName))
                    continue;

                bool hasDeps = pkg.Dependencies != null && pkg.Dependencies.Length > 0;
                bool isExpanded = hasDeps && expandedPackages.Contains(pkg.PackageName);

                GUILayout.BeginVertical(rowStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label(pkg.PackageName, boldLabelStyle, GUILayout.MinWidth(230f));
                GUILayout.Label(pkg.PackageType.ToString(), miniLabelStyle, GUILayout.Width(86f));

                Color prev = GUI.color;
                if (pkg.IsResident)
                    GUI.color = new Color(0.45f, 0.85f, 1f, 1f);
                else if (pkg.RefCount == 0)
                    GUI.color = new Color(1f, 0.82f, 0.35f, 1f);
                else
                    GUI.color = new Color(0.55f, 0.95f, 0.55f, 1f);

                string refLabel = pkg.IsResident ? $"Ref:{pkg.RefCount} [Res]" : $"Ref:{pkg.RefCount}";
                GUILayout.Label(refLabel, boldLabelStyle, GUILayout.Width(96f));
                GUI.color = prev;

                GUILayout.Label(VFSUtility.FormatBytes(pkg.Size), miniLabelStyle, GUILayout.Width(76f));
                GUILayout.Label(pkg.Status.ToString(), miniLabelStyle, GUILayout.Width(64f));

                if (hasDeps)
                {
                    if (GUILayout.Button(isExpanded ? $"Deps({pkg.Dependencies.Length}) v" : $"Deps({pkg.Dependencies.Length}) >", GUILayout.Width(78f)))
                    {
                        if (isExpanded)
                            expandedPackages.Remove(pkg.PackageName);
                        else
                            expandedPackages.Add(pkg.PackageName);
                    }
                }
                else
                {
                    GUILayout.Space(82f);
                }

                GUILayout.EndHorizontal();

                if (isExpanded)
                {
                    for (int d = 0; d < pkg.Dependencies.Length; d++)
                        GUILayout.Label($"    -> {pkg.Dependencies[d]}", miniLabelStyle);
                }

                GUILayout.EndVertical();
            }
        }

        private void DrawAssets(VFSRuntimeSnapshot snap)
        {
            if (snap.Assets.Count == 0)
            {
                GUILayout.Label("No tracked runtime assets.", miniLabelStyle);
                return;
            }

            for (int i = 0; i < snap.Assets.Count; i++)
            {
                VFSAssetSnapshot asset = snap.Assets[i];
                if (!MatchesFilter(asset.VfsPath) && !MatchesFilter(asset.PackageName))
                    continue;

                GUILayout.BeginHorizontal(rowStyle);
                GUILayout.Label(asset.VfsPath, boldLabelStyle, GUILayout.MinWidth(230f));
                GUILayout.Label(asset.Kind.ToString(), miniLabelStyle, GUILayout.Width(62f));

                Color prev = GUI.color;
                GUI.color = asset.RefCount > 0 ? new Color(0.55f, 0.95f, 0.55f, 1f) : new Color(1f, 0.82f, 0.35f, 1f);
                GUILayout.Label($"Ref:{asset.RefCount}", boldLabelStyle, GUILayout.Width(58f));
                GUI.color = prev;

                GUILayout.Label(asset.Status.ToString(), miniLabelStyle, GUILayout.Width(64f));
                GUILayout.Label(asset.PackageName, miniLabelStyle, GUILayout.MinWidth(160f));
                GUILayout.EndHorizontal();
            }
        }

        private void DrawScenes(VFSRuntimeSnapshot snap)
        {
            if (snap.Scenes.Count == 0)
            {
                GUILayout.Label("No VFS-tracked active scenes.", miniLabelStyle);
                return;
            }

            for (int i = 0; i < snap.Scenes.Count; i++)
            {
                VFSSceneSnapshot scene = snap.Scenes[i];
                if (!MatchesFilter(scene.VfsPath) && !MatchesFilter(scene.SceneName))
                    continue;

                GUILayout.BeginHorizontal(rowStyle);
                GUILayout.Label(scene.VfsPath, boldLabelStyle, GUILayout.MinWidth(220f));
                GUILayout.Label(scene.SceneName, miniLabelStyle, GUILayout.Width(140f));
                GUILayout.Label(scene.Status.ToString(), miniLabelStyle, GUILayout.Width(68f));
                GUILayout.Label(scene.PackageName, miniLabelStyle, GUILayout.MinWidth(160f));
                GUILayout.EndHorizontal();
            }
        }

        private async UniTaskVoid UnloadAndRefreshAsync()
        {
            await VirtualFileSystem.UnloadUnusedAsync(unloadUnityUnusedAssets: true);
            MarkDirty();
        }

        private async UniTaskVoid ClearUnusedCacheAndRefreshAsync()
        {
            await VirtualFileSystem.ClearUnusedCacheAsync();
            MarkDirty();
        }

        private void RefreshDataIfNeeded()
        {
            float now = Time.realtimeSinceStartup;
            if (cachedSnapshot == null || now - lastSnapshotTime >= 0.25f)
            {
                cachedSnapshot = VirtualFileSystem.CaptureDiagnosticsSnapshot();
                lastSnapshotTime = now;
            }

            if (now - lastCacheSizeTime >= 1.0f)
            {
                cachedPersistentBytes = VirtualFileSystem.GetPersistentCacheSizeBytes();
                lastCacheSizeTime = now;
            }
        }

        private bool MatchesFilter(string text)
        {
            if (string.IsNullOrWhiteSpace(searchFilter))
                return true;
            return !string.IsNullOrEmpty(text) && text.IndexOf(searchFilter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void EnsureStyles()
        {
            if (boxStyle != null)
                return;

            boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(8, 8, 6, 6) };
            rowStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(6, 6, 3, 3), margin = new RectOffset(0, 0, 2, 2) };
            headerStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 12, wordWrap = true };
            boldLabelStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 11 };
            miniLabelStyle = new GUIStyle(GUI.skin.label) { fontSize = 11 };
        }

        private static void ClampRectToScreen(ref Rect rect, float minW, float minH)
        {
            float maxW = Mathf.Max(minW, Screen.width - 16f);
            float maxH = Mathf.Max(minH, Screen.height - 16f);
            rect.width = Mathf.Clamp(rect.width, minW, maxW);
            rect.height = Mathf.Clamp(rect.height, minH, maxH);
            rect.x = Mathf.Clamp(rect.x, 4f, Mathf.Max(4f, Screen.width - rect.width - 4f));
            rect.y = Mathf.Clamp(rect.y, 4f, Mathf.Max(4f, Screen.height - rect.height - 4f));
        }
    }
}
