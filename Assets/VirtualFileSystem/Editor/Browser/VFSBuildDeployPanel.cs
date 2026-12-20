using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS「构建与部署」页签面板：
    /// 1. 构建配置（PlayerSettings.bundleVersion 即应用版本 AppVersion、业务手动输入 ResVersion、防覆盖已有历史版本）
    /// 2. 差量导出（应用版本 + 基准 -> 目标 + 实时 Diff 预览 + 文件夹/Zip 下拉导出）
    /// 3. 全部应用版本的历史版本列表（自动填满剩余高度；行内提供全量导出与随包覆盖 / 删除版本）
    /// </summary>
    internal sealed class VFSBuildDeployPanel
    {
        private enum HistorySortColumn
        {
            AppVersion = 0,
            ResVersion = 1,
            BuildTime = 2,
            PackageCount = 3,
            TotalBytes = 4
        }

        private readonly Action repaintCallback;
        private readonly Action<VFSGroupingResult> onDryRunAnalyzed;
        private readonly Func<DateTime?> getLastAnalyzedTime;

        private Vector2 historyScroll;

        private string cachedAppVersion = string.Empty;
        private string customResVersionInput = string.Empty;

        private List<VFSBuiltVersionInfo> historyVersions = new List<VFSBuiltVersionInfo>();
        private readonly List<string> availableAppVersions = new List<string>();
        private HistorySortColumn sortColumn = HistorySortColumn.BuildTime;
        private bool sortAscending;

        // 差量导出选择器：先选应用版本，再明确选择 基准 -> 目标
        private string selectedIncAppVersion = string.Empty;
        private string selectedIncBaselineVersion = string.Empty;
        private string selectedIncTargetVersion = string.Empty;

        private string cachedDiffKey = string.Empty;
        private IncrementalDiffPreview cachedDiffPreview;
        private VFSBuildInStatus buildInStatus;

        private static GUIStyle rightMiniStyle;
        private static GUIStyle primaryBuildBtnStyle;
        private static GUIStyle headerMiniStyle;
        private static GUIStyle rightHeaderMiniStyle;
        private static Texture newBadgeIcon;

        public VFSBuildDeployPanel(
            Action repaintCallback,
            Action<VFSGroupingResult> onDryRunAnalyzed = null,
            Func<DateTime?> getLastAnalyzedTime = null)
        {
            this.repaintCallback = repaintCallback;
            this.onDryRunAnalyzed = onDryRunAnalyzed;
            this.getLastAnalyzedTime = getLastAnalyzedTime;
            RefreshHistory();
        }

        public void RefreshHistory()
        {
            cachedAppVersion = VFSEditorPaths.CurrentAppVersion;
            historyVersions = VFSDeploymentUtility.ListAllBuiltVersions();

            availableAppVersions.Clear();
            var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < historyVersions.Count; i++)
            {
                string appVer = historyVersions[i].AppVersion;
                if (!string.IsNullOrEmpty(appVer) && seenApps.Add(appVer))
                    availableAppVersions.Add(appVer);
            }

            if (availableAppVersions.Count == 0)
            {
                selectedIncAppVersion = string.Empty;
                selectedIncBaselineVersion = string.Empty;
                selectedIncTargetVersion = string.Empty;
            }
            else
            {
                if (string.IsNullOrEmpty(selectedIncAppVersion) || !seenApps.Contains(selectedIncAppVersion))
                {
                    selectedIncAppVersion = seenApps.Contains(cachedAppVersion)
                        ? cachedAppVersion
                        : availableAppVersions[0];
                }

                SyncIncrementalSelectionForCurrentApp();
            }

            ApplyHistorySort();
            buildInStatus = VFSDeploymentUtility.InspectBuildInDirectory();

            cachedDiffKey = string.Empty;
            cachedDiffPreview = default;
            repaintCallback?.Invoke();
        }

        public void OnGUI()
        {
            // 仅在 Layout 阶段检测 PlayerSettings.bundleVersion 变更，避免 Layout/Repaint 阶段状态不一致
            if (Event.current.type == EventType.Layout)
            {
                string currentApp = VFSEditorPaths.CurrentAppVersion;
                if (!string.Equals(currentApp, cachedAppVersion, StringComparison.OrdinalIgnoreCase))
                    RefreshHistory();
            }

            DrawBuildSection();
            EditorGUILayout.Space(6f);

            // 中部：差量导出
            DrawIncrementalExportSection();
            EditorGUILayout.Space(6f);

            // 底部：历史版本列表（叶子布局直接占满剩余全部高度）
            DrawHistoryListSection();
            EditorGUILayout.Space(2f);

            // 最底部状态条：实时展示当前 StreamingAssets 随包目录状态
            DrawBuildInStatusBar();
        }

        private void DrawBuildInStatusBar()
        {
            Rect barRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight + 6f);
            Color bg = EditorGUIUtility.isProSkin
                ? new Color(0.18f, 0.18f, 0.18f, 1f)
                : new Color(0.84f, 0.84f, 0.84f, 1f);
            Color border = EditorGUIUtility.isProSkin
                ? new Color(0.11f, 0.11f, 0.11f, 1f)
                : new Color(0.65f, 0.65f, 0.65f, 1f);

            EditorGUI.DrawRect(barRect, bg);
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.y, barRect.width, 1f), border);
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.yMax - 1f, barRect.width, 1f), border);

            const float openBtnW = 46f;
            const float clearBtnW = 62f;
            float btnY = barRect.y + 3f;
            float btnH = barRect.height - 6f;

            var openRect = new Rect(barRect.xMax - openBtnW - 4f, btnY, openBtnW, btnH);
            var clearRect = new Rect(openRect.x - clearBtnW - 4f, btnY, clearBtnW, btnH);
            var labelRect = new Rect(barRect.x + 6f, barRect.y + 2f, Mathf.Max(60f, clearRect.x - barRect.x - 10f), barRect.height - 4f);

            bool appMismatch = (buildInStatus.State == VFSBuildInState.Complete || buildInStatus.State == VFSBuildInState.Partial) &&
                !string.Equals(buildInStatus.AppVersion, VFSEditorPaths.CurrentAppVersion, StringComparison.OrdinalIgnoreCase);

            string statusText;
            Color textColor = GUI.color;
            switch (buildInStatus.State)
            {
                case VFSBuildInState.Empty:
                    statusText = "随包 (StreamingAssets): 空（无随包资源）";
                    break;
                case VFSBuildInState.Complete:
                    statusText = appMismatch
                        ? $"⚠ 随包 (StreamingAssets): {buildInStatus.AppVersion} / {buildInStatus.ResVersion}（{buildInStatus.PresentPackageCount}/{buildInStatus.TotalPackageCount} 包 · {VFSUtility.FormatBytes(buildInStatus.PresentBytes)} · 与当前应用版本 {VFSEditorPaths.CurrentAppVersion} 不匹配）"
                        : $"随包 (StreamingAssets): {buildInStatus.AppVersion} / {buildInStatus.ResVersion}（{buildInStatus.PresentPackageCount}/{buildInStatus.TotalPackageCount} 包 · {VFSUtility.FormatBytes(buildInStatus.PresentBytes)} · 完整）";
                    if (appMismatch)
                        textColor = new Color(1f, 0.55f, 0.35f);
                    break;
                case VFSBuildInState.Partial:
                    statusText = appMismatch
                        ? $"⚠ 随包 (StreamingAssets): {buildInStatus.AppVersion} / {buildInStatus.ResVersion}（{buildInStatus.PresentPackageCount}/{buildInStatus.TotalPackageCount} 包 · {VFSUtility.FormatBytes(buildInStatus.PresentBytes)} · 部分随包 · 应用版本不匹配）"
                        : $"随包 (StreamingAssets): {buildInStatus.AppVersion} / {buildInStatus.ResVersion}（{buildInStatus.PresentPackageCount}/{buildInStatus.TotalPackageCount} 包 · {VFSUtility.FormatBytes(buildInStatus.PresentBytes)} · 部分随包）";
                    textColor = appMismatch ? new Color(1f, 0.55f, 0.35f) : new Color(0.96f, 0.78f, 0.34f);
                    break;
                default:
                    statusText = $"⚠ 随包 (StreamingAssets): 异常（{buildInStatus.Detail}）";
                    textColor = new Color(1f, 0.45f, 0.45f);
                    break;
            }

            Color prevColor = GUI.color;
            GUI.color = textColor;
            EditorGUI.LabelField(labelRect, new GUIContent(statusText, VFSPaths.BuildInRootDirectory), EditorStyles.miniLabel);
            GUI.color = prevColor;

            using (new EditorGUI.DisabledScope(!buildInStatus.HasAnyFiles))
            {
                if (GUI.Button(clearRect, "清空随包", EditorStyles.miniButton))
                    DeferAction(HandleClearBuildIn);
            }

            if (GUI.Button(openRect, "打开", EditorStyles.miniButton))
                DeferAction(() => OpenFolderSafely(VFSPaths.BuildInRootDirectory));
        }

        private void DrawBuildSection()
        {
            EditorGUILayout.LabelField("1. 构建配置", EditorStyles.boldLabel);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUI.BeginChangeCheck();
            string bundleVer = EditorGUILayout.TextField("应用版本 (AppVersion)", PlayerSettings.bundleVersion);
            if (EditorGUI.EndChangeCheck())
            {
                PlayerSettings.bundleVersion = bundleVer;
                cachedAppVersion = VFSEditorPaths.CurrentAppVersion;
                repaintCallback?.Invoke();
            }

            bool appVersionValid = VFSVersion.TryParse(PlayerSettings.bundleVersion, out _);
            EditorGUILayout.LabelField(
                $"输出仓库: {VFSEditorPaths.GetBuildOutputDirectory(VFSPaths.CurrentPlatform, VFSEditorPaths.CurrentAppVersion)}",
                EditorStyles.miniLabel);

            EditorGUILayout.Space(2f);
            customResVersionInput = EditorGUILayout.TextField("资源版本 (ResVersion)", customResVersionInput);

            string trimmedVer = (customResVersionInput ?? string.Empty).Trim();
            bool hasInput = !string.IsNullOrEmpty(trimmedVer);
            bool validFormat = hasInput && VFSVersion.TryParse(trimmedVer, out _);
            bool alreadyExists = appVersionValid && validFormat &&
                File.Exists(VFSEditorPaths.GetBuildManifestBinaryPath(VFSPaths.CurrentPlatform, VFSEditorPaths.CurrentAppVersion, trimmedVer));

            bool canBuild = appVersionValid && validFormat && !alreadyExists;
            if (!appVersionValid)
            {
                DrawErrorHint("应用版本（PlayerSettings.bundleVersion）格式非法（仅允许字母、数字、点、下划线与连字符，禁止路径字符）。");
            }
            else if (!hasInput)
            {
                EditorGUILayout.LabelField("请输入本次构建的资源版本号（如 1.0.0；仅允许字母、数字、点、下划线与连字符）。", EditorStyles.miniLabel);
            }
            else if (!validFormat)
            {
                DrawErrorHint("资源版本号格式非法（仅允许字母、数字、点、下划线与连字符，禁止路径字符）。");
            }
            else if (alreadyExists)
            {
                DrawErrorHint($"应用版本 '{VFSEditorPaths.CurrentAppVersion}' 下资源版本 '{trimmedVer}' 已存在，已拦截防覆盖历史基线；请更换版本号或先删除旧版本。");
            }
            else
            {
                EditorGUILayout.LabelField($"就绪：将在应用版本 '{VFSEditorPaths.CurrentAppVersion}' 下构建新版本 '{trimmedVer}'。", EditorStyles.miniLabel);
            }

            EditorGUILayout.Space(4f);
            EditorGUILayout.BeginHorizontal();

            // 左侧：试算分析按钮（独立于版本号校验，直接显示最近分析时间）
            DateTime? lastAnalyzed = getLastAnalyzedTime?.Invoke();
            string analyzeLabel = lastAnalyzed.HasValue
                ? $"试算分析（{lastAnalyzed.Value:HH:mm:ss}）"
                : "试算分析";
            Rect analyzeRect = GUILayoutUtility.GetRect(156f, 32f, GUILayout.Width(176f), GUILayout.Height(32f));
            bool analyzeHovered = analyzeRect.Contains(Event.current.mousePosition);
            Color analyzeBg = EditorGUIUtility.isProSkin
                ? (analyzeHovered ? new Color(0.24f, 0.44f, 0.66f, 1f) : new Color(0.18f, 0.35f, 0.54f, 1f))
                : (analyzeHovered ? new Color(0.26f, 0.48f, 0.72f, 1f) : new Color(0.20f, 0.40f, 0.62f, 1f));
            EditorGUI.DrawRect(analyzeRect, new Color(0.11f, 0.22f, 0.36f, 1f));
            EditorGUI.DrawRect(new Rect(analyzeRect.x + 1f, analyzeRect.y + 1f, analyzeRect.width - 2f, analyzeRect.height - 2f), analyzeBg);
            if (GUI.Button(analyzeRect, analyzeLabel, GetPrimaryBuildButtonStyle()))
            {
                DeferAction(ExecuteDryRunAnalysis);
            }

            GUILayout.Space(6f);

            // 右侧：一键构建资源包主按钮
            using (new EditorGUI.DisabledScope(!canBuild))
            {
                Rect btnRect = GUILayoutUtility.GetRect(120f, 32f, GUILayout.ExpandWidth(true), GUILayout.Height(32f));
                bool hovered = btnRect.Contains(Event.current.mousePosition) && canBuild;
                Color bg = EditorGUIUtility.isProSkin
                    ? (hovered ? new Color(0.24f, 0.62f, 0.34f, 1f) : new Color(0.18f, 0.50f, 0.27f, 1f))
                    : (hovered ? new Color(0.26f, 0.68f, 0.36f, 1f) : new Color(0.20f, 0.58f, 0.30f, 1f));
                EditorGUI.DrawRect(btnRect, new Color(0.10f, 0.32f, 0.16f, 1f));
                EditorGUI.DrawRect(new Rect(btnRect.x + 1f, btnRect.y + 1f, btnRect.width - 2f, btnRect.height - 2f), bg);

                if (GUI.Button(btnRect, "一键构建资源包", GetPrimaryBuildButtonStyle()))
                {
                    string versionToBuild = trimmedVer;
                    DeferAction(() => ExecuteBuild(versionToBuild));
                }
            }

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawHistoryListSection()
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"3. 历史版本（共 {historyVersions.Count} 个版本）", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("刷新", EditorStyles.miniButton, GUILayout.Width(46f)))
                DeferAction(RefreshHistory);
            if (GUILayout.Button("构建目录", EditorStyles.miniButton, GUILayout.Width(64f)))
                DeferAction(() => OpenFolderSafely(VFSEditorPaths.GetBuildPlatformRootDirectory(VFSPaths.CurrentPlatform)));
            EditorGUILayout.EndHorizontal();

            Rect boxRect = GUILayoutUtility.GetRect(
                GUIContent.none,
                GUIStyle.none,
                GUILayout.ExpandWidth(true),
                GUILayout.ExpandHeight(true),
                GUILayout.MinHeight(90f));

            if (Event.current.type == EventType.Repaint)
                EditorStyles.helpBox.Draw(boxRect, false, false, false, false);

            var inner = new Rect(boxRect.x + 2f, boxRect.y + 2f, Mathf.Max(0f, boxRect.width - 4f), Mathf.Max(0f, boxRect.height - 4f));

            if (historyVersions.Count == 0)
            {
                var helpRect = new Rect(inner.x + 4f, inner.y + 4f, Mathf.Max(0f, inner.width - 8f), Mathf.Min(38f, Mathf.Max(0f, inner.height - 8f)));
                EditorGUI.HelpBox(helpRect, "当前平台仓库下暂无历史构建版本，请输入资源版本号并点击上方「一键构建资源包」。", MessageType.Info);
                return;
            }

            const float headerH = 20f;
            const float rowH = 22f;
            float viewportH = Mathf.Max(0f, inner.height - headerH);
            float contentH = historyVersions.Count * rowH;
            bool needsVScroll = contentH > viewportH + 0.5f;
            float contentW = Mathf.Max(100f, inner.width - (needsVScroll ? 15f : 0f));

            var headerBgRect = new Rect(inner.x, inner.y, inner.width, headerH);
            DrawHistoryHeaderRow(headerBgRect, new Rect(inner.x, inner.y, contentW, headerH));

            var scrollViewRect = new Rect(inner.x, inner.y + headerH, inner.width, viewportH);
            var contentRect = new Rect(0f, 0f, contentW, contentH);
            historyScroll = GUI.BeginScrollView(scrollViewRect, historyScroll, contentRect, false, false);
            for (int i = 0; i < historyVersions.Count; i++)
                DrawHistoryRow(historyVersions[i], i, new Rect(0f, i * rowH, contentW, rowH));
            GUI.EndScrollView();
        }

        private void DrawHistoryHeaderRow(Rect bgRect, Rect colsRect)
        {
            Color bg = EditorGUIUtility.isProSkin ? new Color(0f, 0f, 0f, 0.22f) : new Color(0f, 0f, 0f, 0.08f);
            EditorGUI.DrawRect(bgRect, bg);

            ComputeHistoryColumns(
                colsRect,
                out _,
                out Rect appRect,
                out Rect resRect,
                out Rect timeRect,
                out Rect countRect,
                out Rect sizeRect,
                out _,
                out _);

            DrawSortableHeaderButton(appRect, "应用版本", HistorySortColumn.AppVersion, rightAligned: false);
            DrawSortableHeaderButton(resRect, "资源版本", HistorySortColumn.ResVersion, rightAligned: false);
            DrawSortableHeaderButton(timeRect, "构建时间", HistorySortColumn.BuildTime, rightAligned: false);
            DrawSortableHeaderButton(countRect, "包数", HistorySortColumn.PackageCount, rightAligned: true);
            DrawSortableHeaderButton(sizeRect, "大小", HistorySortColumn.TotalBytes, rightAligned: true);
        }

        private void DrawSortableHeaderButton(Rect rect, string title, HistorySortColumn column, bool rightAligned)
        {
            bool active = sortColumn == column;
            bool hovered = rect.Contains(Event.current.mousePosition);

            if (hovered)
            {
                Color hoverBg = EditorGUIUtility.isProSkin
                    ? new Color(1f, 1f, 1f, 0.08f)
                    : new Color(0f, 0f, 0f, 0.08f);
                EditorGUI.DrawRect(rect, hoverBg);
                EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            }

            string arrow = active ? (sortAscending ? " ▲" : " ▼") : string.Empty;
            string text = title + arrow;
            GUIStyle style = rightAligned ? GetRightHeaderMiniStyle() : GetHeaderMiniStyle();

            if (GUI.Button(rect, text, style))
            {
                if (sortColumn == column)
                    sortAscending = !sortAscending;
                else
                {
                    sortColumn = column;
                    sortAscending = false;
                }
                ApplyHistorySort();
                repaintCallback?.Invoke();
            }
        }

        private void ApplyHistorySort()
        {
            if (historyVersions == null || historyVersions.Count <= 1)
                return;

            historyVersions.Sort((a, b) =>
            {
                int cmp;
                switch (sortColumn)
                {
                    case HistorySortColumn.AppVersion:
                        cmp = CompareVersionNatural(a.AppVersion, b.AppVersion);
                        if (cmp == 0) cmp = a.BuildTimestampUtc.CompareTo(b.BuildTimestampUtc);
                        break;
                    case HistorySortColumn.ResVersion:
                        cmp = CompareVersionNatural(a.ResVersion, b.ResVersion);
                        if (cmp == 0) cmp = a.BuildTimestampUtc.CompareTo(b.BuildTimestampUtc);
                        break;
                    case HistorySortColumn.PackageCount:
                        cmp = a.PackageCount.CompareTo(b.PackageCount);
                        if (cmp == 0) cmp = a.BuildTimestampUtc.CompareTo(b.BuildTimestampUtc);
                        break;
                    case HistorySortColumn.TotalBytes:
                        cmp = a.TotalBytes.CompareTo(b.TotalBytes);
                        if (cmp == 0) cmp = a.BuildTimestampUtc.CompareTo(b.BuildTimestampUtc);
                        break;
                    default:
                        cmp = a.BuildTimestampUtc.CompareTo(b.BuildTimestampUtc);
                        if (cmp == 0) cmp = CompareVersionNatural(a.ResVersion, b.ResVersion);
                        break;
                }

                return sortAscending ? cmp : -cmp;
            });
        }

        private static int CompareVersionNatural(string a, string b)
        {
            string sa = a ?? string.Empty;
            string sb = b ?? string.Empty;
            int ia = 0;
            int ib = 0;

            while (ia < sa.Length && ib < sb.Length)
            {
                if (char.IsDigit(sa[ia]) && char.IsDigit(sb[ib]))
                {
                    int startA = ia;
                    while (ia < sa.Length && char.IsDigit(sa[ia])) ia++;
                    int startB = ib;
                    while (ib < sb.Length && char.IsDigit(sb[ib])) ib++;

                    string numA = sa.Substring(startA, ia - startA).TrimStart('0');
                    string numB = sb.Substring(startB, ib - startB).TrimStart('0');
                    int lenCmp = numA.Length.CompareTo(numB.Length);
                    if (lenCmp != 0)
                        return lenCmp;
                    int valCmp = string.CompareOrdinal(numA, numB);
                    if (valCmp != 0)
                        return valCmp;
                }
                else
                {
                    int charCmp = char.ToUpperInvariant(sa[ia]).CompareTo(char.ToUpperInvariant(sb[ib]));
                    if (charCmp != 0)
                        return charCmp;
                    ia++;
                    ib++;
                }
            }

            return sa.Length.CompareTo(sb.Length);
        }

        private void DrawHistoryRow(VFSBuiltVersionInfo info, int index, Rect row)
        {
            if ((index & 1) == 1)
            {
                Color alt = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.03f) : new Color(0f, 0f, 0f, 0.03f);
                EditorGUI.DrawRect(row, alt);
            }

            ComputeHistoryColumns(
                row,
                out Rect dotRect,
                out Rect appRect,
                out Rect resRect,
                out Rect timeRect,
                out Rect countRect,
                out Rect sizeRect,
                out Rect exportRect,
                out Rect delRect);

            // 0) 最左侧最新版本绿点（固定占位列，不影响后续文字缩进）
            if (info.IsLatest)
            {
                Texture dotTex = GetNewBadgeIcon();
                if (dotTex != null)
                {
                    const float iconSize = 10f;
                    var iconRect = new Rect(
                        dotRect.x + (dotRect.width - iconSize) * 0.5f,
                        dotRect.y + (dotRect.height - iconSize) * 0.5f,
                        iconSize,
                        iconSize);
                    GUI.DrawTexture(iconRect, dotTex, ScaleMode.ScaleToFit);
                    GUI.Label(dotRect, new GUIContent(string.Empty, "该应用最新版本"));
                }
            }

            // 1) 应用版本  2) 资源版本  3) 时间 / 包数 / 大小
            EditorGUI.LabelField(appRect, info.AppVersion, EditorStyles.miniLabel);
            EditorGUI.LabelField(resRect, info.ResVersion, EditorStyles.miniLabel);
            EditorGUI.LabelField(timeRect, info.BuildTimeLocalText, EditorStyles.miniLabel);
            EditorGUI.LabelField(countRect, $"{info.PackageCount} 包", GetRightMiniStyle());
            EditorGUI.LabelField(sizeRect, VFSUtility.FormatBytes(info.TotalBytes), GetRightMiniStyle());

            if (EditorGUI.DropdownButton(exportRect, new GUIContent("全量导出"), FocusType.Keyboard, EditorStyles.miniPullDown))
            {
                string appVer = info.AppVersion;
                string resVer = info.ResVersion;
                var menu = new GenericMenu();
                menu.AddItem(new GUIContent("导出到文件夹"), false, () => DeferAction(() => HandleExportFull(appVer, resVer, asZip: false)));
                menu.AddItem(new GUIContent("导出为压缩包 (.zip)"), false, () => DeferAction(() => HandleExportFull(appVer, resVer, asZip: true)));
                menu.AddSeparator(string.Empty);
                menu.AddItem(new GUIContent("覆盖到 StreamingAssets 目录"), false, () => DeferAction(() => HandleCopyToBuildIn(appVer, resVer)));
                menu.DropDown(exportRect);
            }

            if (GUI.Button(delRect, "删除版本", EditorStyles.miniButton))
            {
                string appVer = info.AppVersion;
                string resVer = info.ResVersion;
                DeferAction(() => HandleDeleteVersion(appVer, resVer));
            }
        }

        private static void ComputeHistoryColumns(
            Rect row,
            out Rect dotRect,
            out Rect appRect,
            out Rect resRect,
            out Rect timeRect,
            out Rect countRect,
            out Rect sizeRect,
            out Rect exportRect,
            out Rect delRect)
        {
            const float delBtnW = 60f;
            const float exportBtnW = 72f;
            const float sizeW = 70f;
            const float countW = 54f;
            const float timeW = 128f;
            const float dotW = 16f;
            const float appW = 86f;
            const float pad = 4f;

            float y = row.y + 1f;
            float h = row.height - 2f;

            delRect = new Rect(row.xMax - delBtnW - 2f, y, delBtnW, h);
            exportRect = new Rect(delRect.x - exportBtnW - 3f, y, exportBtnW, h);
            sizeRect = new Rect(exportRect.x - sizeW - 6f, y, sizeW, h);
            countRect = new Rect(sizeRect.x - countW - pad, y, countW, h);
            timeRect = new Rect(countRect.x - timeW - pad, y, timeW, h);

            dotRect = new Rect(row.x + 4f, y, dotW, h);
            appRect = new Rect(dotRect.xMax + 2f, y, appW, h);
            float resX = appRect.xMax + 6f;
            float resW = Mathf.Max(60f, timeRect.x - resX - 6f);
            resRect = new Rect(resX, y, resW, h);
        }

        private void DrawIncrementalExportSection()
        {
            EditorGUILayout.LabelField("2. 差量导出", EditorStyles.boldLabel);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            bool hasAnyApp = availableAppVersions.Count > 0;
            string[] appArray = hasAnyApp ? availableAppVersions.ToArray() : new[] { "-" };
            int appIdx = 0;
            if (hasAnyApp)
            {
                for (int i = 0; i < appArray.Length; i++)
                {
                    if (string.Equals(appArray[i], selectedIncAppVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        appIdx = i;
                        break;
                    }
                }
            }

            List<VFSBuiltVersionInfo> incVersions = hasAnyApp ? GetVersionsForApp(appArray[appIdx]) : new List<VFSBuiltVersionInfo>();
            bool hasComparableVersions = incVersions.Count >= 2;

            string[] verNames;
            int baselineIdx = 0;
            int targetIdx = 0;
            if (hasComparableVersions)
            {
                verNames = new string[incVersions.Count];
                for (int i = 0; i < incVersions.Count; i++)
                {
                    verNames[i] = incVersions[i].ResVersion;
                    if (string.Equals(verNames[i], selectedIncBaselineVersion, StringComparison.OrdinalIgnoreCase))
                        baselineIdx = i;
                    if (string.Equals(verNames[i], selectedIncTargetVersion, StringComparison.OrdinalIgnoreCase))
                        targetIdx = i;
                }
            }
            else
            {
                verNames = new[] { "-" };
            }

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!hasAnyApp))
            {
                EditorGUILayout.LabelField("应用", EditorStyles.miniLabel, GUILayout.Width(30f));
                int nextAppIdx = EditorGUILayout.Popup(appIdx, appArray, GUILayout.Width(96f));
                if (hasAnyApp && nextAppIdx != appIdx)
                {
                    string nextApp = appArray[nextAppIdx];
                    DeferAction(() =>
                    {
                        selectedIncAppVersion = nextApp;
                        SyncIncrementalSelectionForCurrentApp();
                        cachedDiffKey = string.Empty;
                        repaintCallback?.Invoke();
                    });
                }
            }

            using (new EditorGUI.DisabledScope(!hasComparableVersions))
            {
                GUILayout.Space(6f);
                EditorGUILayout.LabelField("基准", EditorStyles.miniLabel, GUILayout.Width(30f));
                int nextBaseline = EditorGUILayout.Popup(baselineIdx, verNames, GUILayout.MinWidth(72f));
                if (hasComparableVersions && nextBaseline != baselineIdx)
                {
                    selectedIncBaselineVersion = verNames[nextBaseline];
                    cachedDiffKey = string.Empty;
                }

                EditorGUILayout.LabelField("→", EditorStyles.miniLabel, GUILayout.Width(16f));
                EditorGUILayout.LabelField("目标", EditorStyles.miniLabel, GUILayout.Width(30f));
                int nextTarget = EditorGUILayout.Popup(targetIdx, verNames, GUILayout.MinWidth(72f));
                if (hasComparableVersions && nextTarget != targetIdx)
                {
                    selectedIncTargetVersion = verNames[nextTarget];
                    cachedDiffKey = string.Empty;
                }
            }

            GUILayout.Space(6f);
            bool sameVersion = !hasComparableVersions ||
                string.Equals(selectedIncBaselineVersion, selectedIncTargetVersion, StringComparison.OrdinalIgnoreCase);
            using (new EditorGUI.DisabledScope(sameVersion))
            {
                Rect dropRect = GUILayoutUtility.GetRect(new GUIContent("差量导出"), EditorStyles.miniPullDown, GUILayout.Width(76f), GUILayout.Height(18f));
                if (EditorGUI.DropdownButton(dropRect, new GUIContent("差量导出"), FocusType.Keyboard, EditorStyles.miniPullDown))
                {
                    string appVer = selectedIncAppVersion;
                    string baseVer = selectedIncBaselineVersion;
                    string targetVer = selectedIncTargetVersion;
                    var menu = new GenericMenu();
                    menu.AddItem(new GUIContent("文件夹"), false, () => DeferAction(() => HandleExportIncremental(appVer, baseVer, targetVer, asZip: false)));
                    menu.AddItem(new GUIContent("压缩包 (.zip)"), false, () => DeferAction(() => HandleExportIncremental(appVer, baseVer, targetVer, asZip: true)));
                    menu.DropDown(dropRect);
                }
            }
            EditorGUILayout.EndHorizontal();

            string previewText;
            if (!hasAnyApp)
            {
                previewText = "暂无可用历史版本。";
            }
            else if (!hasComparableVersions)
            {
                previewText = "该应用版本下不足 2 个历史版本，无法生成差量补丁。";
            }
            else
            {
                string diffKey = $"{selectedIncAppVersion}|{selectedIncBaselineVersion}->{selectedIncTargetVersion}";
                if (!string.Equals(diffKey, cachedDiffKey, StringComparison.OrdinalIgnoreCase))
                {
                    cachedDiffKey = diffKey;
                    cachedDiffPreview = VFSDeploymentUtility.PreviewIncrementalDiff(
                        selectedIncAppVersion,
                        selectedIncBaselineVersion,
                        selectedIncTargetVersion);
                }

                previewText = cachedDiffPreview.IsValid
                    ? (string.Equals(selectedIncBaselineVersion, selectedIncTargetVersion, StringComparison.OrdinalIgnoreCase)
                        ? "基准与目标版本相同（0 变更包）。"
                        : $"预计变更导出: {cachedDiffPreview.ChangedPackageCount} 个包（{VFSUtility.FormatBytes(cachedDiffPreview.ChangedBytes)}），跳过未变更: {cachedDiffPreview.SkippedPackageCount} 个包")
                    : "无法计算增量预览。";
            }
            EditorGUILayout.LabelField(previewText, EditorStyles.miniLabel);

            EditorGUILayout.EndVertical();
        }

        private void ExecuteDryRunAnalysis()
        {
            try
            {
                VFSGroupingResult result = VFSBuildPipeline.PreviewGrouping();
                if (onDryRunAnalyzed != null)
                    onDryRunAnalyzed(result);
                else
                    VFSAnalysisWindow.UpdateGroupingResultIfOpen(result);
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("试算分析失败", ex.Message, "确定");
            }
        }

        private void ExecuteBuild(string versionToBuild)
        {
            if (!EditorUtility.DisplayDialog(
                "VFS 构建确认",
                $"即将构建：\n• 应用版本 AppVersion：{VFSEditorPaths.CurrentAppVersion}\n• 资源版本 ResVersion：{versionToBuild}\n• 输出仓库：{VFSEditorPaths.GetBuildOutputDirectory(VFSPaths.CurrentPlatform, VFSEditorPaths.CurrentAppVersion)}\n\n是否继续？",
                "开始构建",
                "取消"))
            {
                return;
            }

            VFSBuildReport report = VFSBuildPipeline.Build(versionToBuild);
            if (report.Succeeded)
            {
                VFSAnalysisWindow.UpdateGroupingResultIfOpen(report.GroupingResult);
                customResVersionInput = string.Empty;
                selectedIncAppVersion = report.Manifest.AppVersion;
                RefreshHistory();
                EditorUtility.DisplayDialog(
                    "构建成功",
                    $"应用版本: {report.Manifest.AppVersion}\n资源版本: {report.Manifest.Version}\n包数: {report.Manifest.Packages.Count}\n显式资源: {report.Manifest.Assets.Count}\n总大小: {VFSUtility.FormatBytes(report.Manifest.ComputeTotalPackageSize())}\n耗时: {report.ElapsedSeconds:F2}s",
                    "确定");
            }
            else
            {
                EditorUtility.DisplayDialog("构建失败", report.Error, "确定");
            }
        }

        private void HandleDeleteVersion(string appVersion, string resVersion)
        {
            OrphanCleanupResult orphanPreview = VFSDeploymentUtility.PreviewDeleteVersionOrphans(appVersion, resVersion);
            string orphanDetail = orphanPreview.SkippedDueToUnreadableManifests
                ? $"警告：检测到其他历史版本清单不可读，本次仅删除该版本清单，将跳过孤儿 .pkg 回收以防误删。\n({orphanPreview.Warning})"
                : orphanPreview.DeletedPackageCount > 0
                    ? $"将同时删除 {orphanPreview.DeletedPackageCount} 个不再被其他版本引用的孤儿 .pkg（释放 {VFSUtility.FormatBytes(orphanPreview.FreedBytes)}）。"
                    : "其他历史版本仍共用全部资源包，本次仅删除该版本清单。";

            if (!EditorUtility.DisplayDialog(
                "删除版本",
                $"确定删除应用版本 '{appVersion}' 下的历史版本 '{resVersion}'？\n\n{orphanDetail}",
                "删除版本",
                "取消"))
            {
                return;
            }

            if (VFSDeploymentUtility.DeleteBuiltVersion(appVersion, resVersion, out OrphanCleanupResult cleaned))
            {
                if (cleaned.SkippedDueToUnreadableManifests)
                    Debug.LogWarning($"[VFS] 已删除版本 {appVersion}/{resVersion}，但因存在不可读历史清单已跳过孤儿 .pkg 回收: {cleaned.Warning}");
                else
                    Debug.Log($"[VFS] 已删除版本 {appVersion}/{resVersion}，同步清理孤儿 .pkg {cleaned.DeletedPackageCount} 个（释放 {VFSUtility.FormatBytes(cleaned.FreedBytes)}）。");
                RefreshHistory();
            }
        }

        private void HandleCopyToBuildIn(string appVersion, string resVersion)
        {
            string currentApp = VFSEditorPaths.CurrentAppVersion;
            if (!string.Equals(appVersion, currentApp, StringComparison.OrdinalIgnoreCase))
            {
                if (!EditorUtility.DisplayDialog(
                    "应用版本不匹配警告",
                    $"所选版本属于应用版本 '{appVersion}'，而当前工程应用版本（PlayerSettings.bundleVersion）为 '{currentApp}'。\n\n继续覆盖会导致按当前工程打出的客户端无法加载该随包清单。是否仍要覆盖到 StreamingAssets 目录？",
                    "仍然覆盖",
                    "取消"))
                {
                    return;
                }
            }

            try
            {
                OfflinePatchExportResult res = VFSDeploymentUtility.CopyVersionToBuildInDirectory(appVersion, resVersion);
                buildInStatus = VFSDeploymentUtility.InspectBuildInDirectory();
                repaintCallback?.Invoke();
                EditorUtility.DisplayDialog(
                    "覆盖完成",
                    $"已覆盖版本 {appVersion} / {res.TargetVersion}（{res.ExportedPackageCount} 个包，{VFSUtility.FormatBytes(res.ExportedBytes)}）到 StreamingAssets 目录。",
                    "确定");
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("覆盖失败", ex.Message, "确定");
            }
        }

        private void HandleClearBuildIn()
        {
            if (!EditorUtility.DisplayDialog(
                "清空 StreamingAssets 随包目录",
                $"确定清空当前平台的随包资源目录？\n\n路径: {VFSPaths.BuildInRootDirectory}",
                "清空随包",
                "取消"))
            {
                return;
            }

            try
            {
                VFSDeploymentUtility.ClearBuildInDirectory();
                buildInStatus = VFSDeploymentUtility.InspectBuildInDirectory();
                repaintCallback?.Invoke();
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("清空失败", ex.Message, "确定");
            }
        }

        private static void HandleExportFull(string appVersion, string resVersion, bool asZip)
        {
            string defaultName = $"VFS_{appVersion}_{resVersion}.zip";

            string target = asZip
                ? EditorUtility.SaveFilePanel("全量导出压缩包 (.zip)", VFSEditorPaths.ProjectRootPath, defaultName, "zip")
                : EditorUtility.OpenFolderPanel($"选择版本 {appVersion}/{resVersion} 全量导出目录", VFSEditorPaths.ProjectRootPath, "");

            if (string.IsNullOrEmpty(target))
                return;

            try
            {
                OfflinePatchExportResult res = VFSDeploymentUtility.ExportVersionPackage(appVersion, resVersion, target, asZip);
                EditorUtility.DisplayDialog(
                    "全量导出完成",
                    $"格式: {(res.IsZip ? "压缩包 (.zip)" : "文件夹")}（离线 / 远端通用）\n应用/资源版本: {appVersion} / {res.TargetVersion}\n包数: {res.ExportedPackageCount} 个（{VFSUtility.FormatBytes(res.ExportedBytes)}）\n路径: {res.ExportPath}",
                    "确定");
                EditorUtility.RevealInFinder(res.ExportPath);
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("导出失败", ex.Message, "确定");
            }
        }

        private static void HandleExportIncremental(string appVersion, string baselineVersion, string targetVersion, bool asZip)
        {
            string defaultName = $"VFS_Patch_{appVersion}_{baselineVersion}_to_{targetVersion}.zip";
            string target = asZip
                ? EditorUtility.SaveFilePanel("差量导出压缩包 (.zip)", VFSEditorPaths.ProjectRootPath, defaultName, "zip")
                : EditorUtility.OpenFolderPanel($"选择差量导出目录 ({appVersion}: {baselineVersion} -> {targetVersion})", VFSEditorPaths.ProjectRootPath, "");

            if (string.IsNullOrEmpty(target))
                return;

            try
            {
                OfflinePatchExportResult res = VFSDeploymentUtility.ExportIncrementalPatch(appVersion, baselineVersion, targetVersion, target, asZip);
                EditorUtility.DisplayDialog(
                    "差量导出完成",
                    $"应用版本: {appVersion}\n基准 → 目标: {res.BaselineVersion} → {res.TargetVersion}\n变更导出: {res.ExportedPackageCount} 个包（{VFSUtility.FormatBytes(res.ExportedBytes)}）\n跳过未变更: {res.SkippedUnchangedCount} 个包\n路径: {res.ExportPath}",
                    "确定");
                EditorUtility.RevealInFinder(res.ExportPath);
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("导出失败", ex.Message, "确定");
            }
        }

        private void SyncIncrementalSelectionForCurrentApp()
        {
            List<VFSBuiltVersionInfo> incVersions = GetVersionsForApp(selectedIncAppVersion);
            if (incVersions.Count == 0)
            {
                selectedIncTargetVersion = string.Empty;
                selectedIncBaselineVersion = string.Empty;
                return;
            }

            if (!ContainsResVersion(incVersions, selectedIncTargetVersion))
                selectedIncTargetVersion = incVersions[0].ResVersion;

            if (incVersions.Count >= 2)
            {
                if (!ContainsResVersion(incVersions, selectedIncBaselineVersion) ||
                    string.Equals(selectedIncBaselineVersion, selectedIncTargetVersion, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIncBaselineVersion = PickDefaultBaseline(incVersions, selectedIncTargetVersion);
                }
            }
            else
            {
                selectedIncBaselineVersion = string.Empty;
            }
        }

        private List<VFSBuiltVersionInfo> GetVersionsForApp(string appVersion)
        {
            var list = new List<VFSBuiltVersionInfo>();
            if (string.IsNullOrEmpty(appVersion))
                return list;

            for (int i = 0; i < historyVersions.Count; i++)
            {
                if (string.Equals(historyVersions[i].AppVersion, appVersion, StringComparison.OrdinalIgnoreCase))
                    list.Add(historyVersions[i]);
            }
            list.Sort((a, b) =>
            {
                int cmp = b.BuildTimestampUtc.CompareTo(a.BuildTimestampUtc);
                return cmp != 0 ? cmp : CompareVersionNatural(b.ResVersion, a.ResVersion);
            });
            return list;
        }

        private static bool ContainsResVersion(List<VFSBuiltVersionInfo> versions, string resVersion)
        {
            if (string.IsNullOrEmpty(resVersion))
                return false;
            for (int i = 0; i < versions.Count; i++)
            {
                if (string.Equals(versions[i].ResVersion, resVersion, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string PickDefaultBaseline(List<VFSBuiltVersionInfo> versions, string targetVer)
        {
            for (int i = 0; i < versions.Count; i++)
            {
                if (!string.Equals(versions[i].ResVersion, targetVer, StringComparison.OrdinalIgnoreCase))
                    return versions[i].ResVersion;
            }
            return string.Empty;
        }

        private static void OpenFolderSafely(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath))
                return;
            Directory.CreateDirectory(dirPath);
            EditorUtility.RevealInFinder(dirPath);
        }

        private static void DeferAction(Action action)
        {
            if (action == null)
                return;
            EditorApplication.delayCall += () => action();
        }

        private static void DrawErrorHint(string text)
        {
            Color prev = GUI.color;
            GUI.color = new Color(1f, 0.45f, 0.45f);
            EditorGUILayout.LabelField(text, EditorStyles.miniBoldLabel);
            GUI.color = prev;
        }

        private static GUIStyle GetRightMiniStyle()
        {
            if (rightMiniStyle == null)
                rightMiniStyle = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
            return rightMiniStyle;
        }

        private static GUIStyle GetHeaderMiniStyle()
        {
            if (headerMiniStyle == null)
                headerMiniStyle = new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleLeft };
            return headerMiniStyle;
        }

        private static GUIStyle GetRightHeaderMiniStyle()
        {
            if (rightHeaderMiniStyle == null)
                rightHeaderMiniStyle = new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleRight };
            return rightHeaderMiniStyle;
        }

        private static Texture GetNewBadgeIcon()
        {
            if (newBadgeIcon == null)
            {
                newBadgeIcon = EditorGUIUtility.FindTexture("d_winbtn_mac_max")
                    ?? EditorGUIUtility.IconContent("d_winbtn_mac_max")?.image
                    ?? EditorGUIUtility.IconContent("winbtn_mac_max")?.image;
            }
            return newBadgeIcon;
        }

        private static GUIStyle GetPrimaryBuildButtonStyle()
        {
            if (primaryBuildBtnStyle == null)
            {
                primaryBuildBtnStyle = new GUIStyle(EditorStyles.boldLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 12
                };
                primaryBuildBtnStyle.normal.textColor = Color.white;
                primaryBuildBtnStyle.hover.textColor = Color.white;
                primaryBuildBtnStyle.active.textColor = new Color(0.90f, 1f, 0.92f, 1f);
            }
            return primaryBuildBtnStyle;
        }
    }
}
