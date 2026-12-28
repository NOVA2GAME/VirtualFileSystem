using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFS「启动配置」页签面板：
    /// - 可视化编辑 StreamingAssets/Nova/vfs_config.xml 中的启动底层参数（Boot 区）；
    /// - 运行期动态参数（Runtime 区）不在面板公开编辑，保存时固定按代码字段默认值输出；
    /// - 采用脏标记 + 显式保存按钮，避免输入过程中频繁写盘与触发 Unity 资源刷新。
    /// </summary>
    internal sealed class VFSBootConfigPanel
    {
        private readonly Action repaintCallback;

        private VFSBootConfig draft;
        private bool fileExists;
        private bool isDirty;
        private string loadError;
        private Vector2 scrollPos;

        private static GUIStyle primarySaveBtnStyle;

        public bool IsDirty => isDirty;

        public VFSBootConfigPanel(Action repaintCallback)
        {
            this.repaintCallback = repaintCallback;
            ReloadFromDisk();
        }

        public void ReloadFromDisk()
        {
            string path = VFSPaths.BootConfigFilePath;
            fileExists = File.Exists(path);
            loadError = null;
            isDirty = false;

            if (!fileExists)
            {
                draft = VFSBootConfig.CreateDefault();
                repaintCallback?.Invoke();
                return;
            }

            try
            {
                string xml = File.ReadAllText(path, Encoding.UTF8);
                draft = VFSBootConfig.ParseXml(xml, path);
            }
            catch (Exception ex)
            {
                draft = VFSBootConfig.CreateDefault();
                loadError = ex.Message;
            }

            repaintCallback?.Invoke();
        }

        public void OnGUI()
        {
            if (draft == null)
                ReloadFromDisk();

            scrollPos = EditorGUILayout.BeginScrollView(scrollPos);
            EditorGUILayout.Space(4f);

            DrawFileStatusSection();
            EditorGUILayout.Space(6f);

            DrawPlayModeSection();
            EditorGUILayout.Space(6f);

            DrawRemoteSection();
            EditorGUILayout.Space(6f);

            DrawPreloadSection();
            EditorGUILayout.Space(8f);

            DrawFooterAndSaveSection();
            EditorGUILayout.Space(6f);

            EditorGUILayout.EndScrollView();
        }

        private void DrawFileStatusSection()
        {
            string path = VFSPaths.BootConfigFilePath;

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("配置文件", EditorStyles.boldLabel, GUILayout.Width(64f));

            string badgeText;
            Color badgeColor;
            if (!string.IsNullOrEmpty(loadError))
            {
                badgeText = "● 文件格式异常";
                badgeColor = new Color(1f, 0.42f, 0.42f);
            }
            else if (!fileExists)
            {
                badgeText = "● 尚未创建";
                badgeColor = new Color(0.96f, 0.78f, 0.34f);
            }
            else if (isDirty)
            {
                badgeText = "● 未保存 *";
                badgeColor = new Color(0.96f, 0.78f, 0.34f);
            }
            else
            {
                badgeText = "● 已同步";
                badgeColor = new Color(0.45f, 0.85f, 0.48f);
            }

            Color prevColor = GUI.color;
            GUI.color = badgeColor;
            EditorGUILayout.LabelField(badgeText, EditorStyles.miniBoldLabel, GUILayout.Width(100f));
            GUI.color = prevColor;

            GUILayout.FlexibleSpace();

            if (GUILayout.Button("重新读取", EditorStyles.miniButton, GUILayout.Width(64f)))
            {
                if (!isDirty || EditorUtility.DisplayDialog("放弃未保存修改", "当前存在未保存的修改，确定从磁盘重新读取配置文件？", "重新读取", "取消"))
                    ReloadFromDisk();
            }

            using (new EditorGUI.DisabledScope(!File.Exists(path)))
            {
                if (GUILayout.Button("定位文件", EditorStyles.miniButton, GUILayout.Width(64f)))
                    PingOrRevealConfigFile(path);

                if (GUILayout.Button("打开文件", EditorStyles.miniButton, GUILayout.Width(64f)))
                    EditorUtility.OpenWithDefaultApp(path);
            }

            if (GUILayout.Button("重置为默认离线", EditorStyles.miniButton, GUILayout.Width(96f)))
                HandleResetToDefaultStandalone();

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"路径：{path}", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("与 StreamingAssets/Nova/{Platform}/ 随包资源目录平级隔离，覆盖或清空随包资源时不会影响本配置文件。", EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();

            if (!string.IsNullOrEmpty(loadError))
            {
                EditorGUILayout.HelpBox(
                    $"当前磁盘配置文件解析失败（下方已暂加载默认值，可修改后点击「保存配置」覆盖修复，或点击「打开文件」手工修正后「重新读取」）：\n{loadError}",
                    MessageType.Error);
            }
            else if (!fileExists)
            {
                EditorGUILayout.HelpBox(
                    "尚未生成 vfs_config.xml。真实运行后端（Player 与 Editor 真实 AB 模式）启动时必须存在该配置文件，否则 InitAsync() 会直接报错。请确认下方参数后点击「生成并保存配置」。",
                    MessageType.Warning);
            }
        }

        private void DrawPlayModeSection()
        {
            EditorGUILayout.LabelField("1. 运行模式（PlayMode）", EditorStyles.boldLabel);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUI.BeginChangeCheck();
            VFSPlayMode nextMode = (VFSPlayMode)EditorGUILayout.EnumPopup("运行模式", draft.PlayMode);
            if (EditorGUI.EndChangeCheck())
            {
                draft.PlayMode = nextMode;
                MarkDirty();
            }

            string modeTip;
            MessageType tipType;
            switch (draft.PlayMode)
            {
                case VFSPlayMode.Standalone:
                    modeTip =
                        "Standalone（纯离线）：不发起任何网络请求，优先使用持久化目录完整清单（AssetFiles/version.txt），缺失或不完整时安全回退随包目录。\n" +
                        "提示：Windows 交付包可提前在下方预填远端配置作为备用参数；现场如需应急拉取线上补丁，只需将 vfs_config.xml 中的 PlayMode 临时改为 WeakOnline，拉完再改回 Standalone。";
                    tipType = MessageType.Info;
                    break;
                case VFSPlayMode.WeakOnline:
                    modeTip =
                        "WeakOnline（弱联网 · 推荐用于远程测完转离线 / 离线包应急热更）：启动时尝试一次全量热更，全部新包落盘并校验通过后原子更新 AssetFiles/version.txt，进入业务后运行期 100% 离线。\n" +
                        "拉取完成后可直接将 PlayMode 改回 Standalone 离线运行最新资源。";
                    tipType = MessageType.Info;
                    break;
                default:
                    modeTip =
                        "Online（强联网 · 按需边玩边下）：强制与远端协商最新清单并按需下载缺失资源包，但不会覆写离线 version.txt 指针。\n" +
                        "注意：若用 Online 跑完后直接改回 Standalone，本地仍指向旧离线版本，不适合用于“远程同步后转离线交付”场景（该场景请选 WeakOnline）。";
                    tipType = MessageType.Warning;
                    break;
            }

            EditorGUILayout.HelpBox(modeTip, tipType);
            EditorGUILayout.EndVertical();
        }

        private void DrawRemoteSection()
        {
            bool isRemoteMode = draft.PlayMode != VFSPlayMode.Standalone;

            EditorGUILayout.LabelField("2. 远端服务与下载配置", EditorStyles.boldLabel);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            if (!isRemoteMode)
            {
                EditorGUILayout.LabelField(
                    "当前为 Standalone 纯离线模式：以下配置仍可预填并随配置文件保存（运行期不会使用），便于后续直接切换 PlayMode 启用远端更新。",
                    EditorStyles.miniLabel);
            }

            EditorGUI.BeginChangeCheck();
            string nextUrl = EditorGUILayout.TextField(
                new GUIContent("远端根地址 (RemoteBaseUrl)", "例如 https://cdn.example.com/vfs 或 http://127.0.0.1:8080/vfs"),
                draft.RemoteBaseUrl ?? string.Empty);
            bool nextAppend = EditorGUILayout.Toggle(
                new GUIContent("自动追加平台与应用版本", "启用后自动拼接 {Platform}/{AppVersion}，与 VFSBuild 输出目录结构 100% 一致"),
                draft.AppendPlatformAndAppVersion);

            string sampleSubPath = VFSPaths.GetRemoteAppRootRelativePath(VFSPaths.CurrentPlatform, VFSEditorPaths.CurrentAppVersion);
            string appendStyleHint = nextAppend
                ? $"路径样式：{{RemoteBaseUrl}}/{sampleSubPath}/version.txt（与 VFSBuild 多平台/多版本目录结构同构）"
                : "路径样式：{RemoteBaseUrl}/version.txt（不追加子目录，适用于直接指向单版本扁平目录）";
            EditorGUILayout.LabelField(appendStyleHint, EditorStyles.miniLabel);

            int nextConcurrency = EditorGUILayout.IntField(
                new GUIContent("最大下载并发数", "批量下载与 WeakOnline 全量更新的并发连接数上限（最小为 1）"),
                draft.MaxConcurrentDownloads);

            if (EditorGUI.EndChangeCheck())
            {
                draft.RemoteBaseUrl = nextUrl;
                draft.AppendPlatformAndAppVersion = nextAppend;
                draft.MaxConcurrentDownloads = Mathf.Max(1, nextConcurrency);
                MarkDirty();
            }

            string trimmedUrl = (draft.RemoteBaseUrl ?? string.Empty).Trim();
            if (isRemoteMode)
            {
                if (string.IsNullOrEmpty(trimmedUrl))
                {
                    EditorGUILayout.HelpBox("当前为联网模式，必须填写 RemoteBaseUrl（例如 https://cdn.example.com/vfs）。", MessageType.Error);
                }
                else if (!VFSBootConfig.IsValidHttpUrl(trimmedUrl))
                {
                    EditorGUILayout.HelpBox("RemoteBaseUrl 必须是有效的 http:// 或 https:// 绝对地址。", MessageType.Error);
                }
                else
                {
                    DrawRemoteUrlPreview();
                }
            }
            else if (!string.IsNullOrEmpty(trimmedUrl))
            {
                if (!VFSBootConfig.IsValidHttpUrl(trimmedUrl))
                {
                    EditorGUILayout.HelpBox(
                        "预填的 RemoteBaseUrl 不是有效的 http:// 或 https:// 绝对地址（Standalone 离线模式不受影响，但切换为联网模式前需修正）。",
                        MessageType.Warning);
                }
                else
                {
                    DrawRemoteUrlPreview();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawRemoteUrlPreview()
        {
            string preview = draft.ResolveEffectiveRemoteBaseUrl(VFSPaths.CurrentPlatform, VFSEditorPaths.CurrentAppVersion);
            EditorGUILayout.Space(2f);
            EditorGUILayout.LabelField("最终请求根地址预览：", EditorStyles.miniBoldLabel);
            EditorGUILayout.SelectableLabel(preview, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight + 2f));
            EditorGUILayout.LabelField(
                $"版本文件完整 URL：{preview}/{VFSPaths.GetRemoteVersionRelativePath()}",
                EditorStyles.miniLabel);
        }

        private void DrawPreloadSection()
        {
            EditorGUILayout.LabelField("3. 常驻着色器初始化策略", EditorStyles.boldLabel);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUI.BeginChangeCheck();
            bool nextAutoLoad = EditorGUILayout.Toggle(
                new GUIContent("启动时自动加载常驻着色器", "关闭后需由业务在合适时机手动调用 VirtualFileSystem.PreloadResidentShadersAsync()"),
                draft.AutoLoadResidentShaders);
            if (EditorGUI.EndChangeCheck())
            {
                draft.AutoLoadResidentShaders = nextAutoLoad;
                MarkDirty();
            }

            using (new EditorGUI.DisabledScope(!draft.AutoLoadResidentShaders))
            {
                EditorGUI.BeginChangeCheck();
                bool nextWarmUp = EditorGUILayout.Toggle(
                    new GUIContent("自动预热 Shader 变体集", "加载 vfs_custom_shaders 后自动执行 ShaderVariantCollection.WarmUp()"),
                    draft.WarmUpShaderVariants);
                if (EditorGUI.EndChangeCheck())
                {
                    draft.WarmUpShaderVariants = nextWarmUp;
                    MarkDirty();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawFooterAndSaveSection()
        {
            EditorGUILayout.HelpBox(
                "关于运行期动态参数：LogLoadErrors、IdleUnloadDelaySeconds、EnableRuntimeMonitor 不在本面板公开编辑，" +
                "保存时将直接按代码默认值写入 <Runtime> 节点；业务层可在运行期通过 VFS API 动态覆盖修改。",
                MessageType.None);

            EditorGUILayout.Space(4f);

            string validationError = GetValidationError();
            bool canSave = string.IsNullOrEmpty(validationError) && (isDirty || !fileExists || !string.IsNullOrEmpty(loadError));
            string saveLabel = fileExists ? (isDirty ? "保存配置 *" : "保存配置") : "生成并保存配置";

            using (new EditorGUI.DisabledScope(!canSave))
            {
                Rect btnRect = GUILayoutUtility.GetRect(120f, 32f, GUILayout.ExpandWidth(true), GUILayout.Height(32f));
                bool hovered = canSave && btnRect.Contains(Event.current.mousePosition);
                Color bg = EditorGUIUtility.isProSkin
                    ? (hovered ? new Color(0.24f, 0.62f, 0.34f, 1f) : new Color(0.18f, 0.50f, 0.27f, 1f))
                    : (hovered ? new Color(0.26f, 0.68f, 0.36f, 1f) : new Color(0.20f, 0.58f, 0.30f, 1f));
                EditorGUI.DrawRect(btnRect, new Color(0.10f, 0.32f, 0.16f, 1f));
                EditorGUI.DrawRect(new Rect(btnRect.x + 1f, btnRect.y + 1f, btnRect.width - 2f, btnRect.height - 2f), bg);

                if (GUI.Button(btnRect, saveLabel, GetPrimarySaveButtonStyle()))
                    SaveToDisk();
            }
        }

        private string GetValidationError()
        {
            try
            {
                draft.Validate();
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private void SaveToDisk()
        {
            string path = VFSPaths.BootConfigFilePath;
            try
            {
                // 运行期动态参数固定按代码默认值输出，不保留或暴露面板外编辑态
                draft.ResetRuntimeDefaults();
                draft.Validate(path);

                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string xml = draft.ToXmlString();
                File.WriteAllText(path, xml, new UTF8Encoding(false));

                fileExists = true;
                isDirty = false;
                loadError = null;
                AssetDatabase.Refresh();
                Debug.Log($"[VFS] 已保存启动配置文件：{path}（PlayMode={draft.PlayMode}）");
                repaintCallback?.Invoke();
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("保存启动配置失败", ex.Message, "确定");
            }
        }

        private void HandleResetToDefaultStandalone()
        {
            if (!EditorUtility.DisplayDialog(
                "重置为默认离线配置",
                "将把启动配置重置为默认 Standalone 离线配置并立即写入 vfs_config.xml，是否继续？",
                "重置并保存",
                "取消"))
            {
                return;
            }

            draft = VFSBootConfig.CreateDefault();
            SaveToDisk();
        }

        private void MarkDirty()
        {
            isDirty = true;
            repaintCallback?.Invoke();
        }

        private static void PingOrRevealConfigFile(string fullPath)
        {
            string projectRoot = VFSEditorPaths.ProjectRootPath.Replace('\\', '/').TrimEnd('/');
            string normalized = fullPath.Replace('\\', '/');
            if (normalized.StartsWith(projectRoot + "/", StringComparison.OrdinalIgnoreCase))
            {
                string assetPath = normalized.Substring(projectRoot.Length + 1);
                UnityEngine.Object asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(assetPath);
                if (asset != null)
                {
                    EditorGUIUtility.PingObject(asset);
                    Selection.activeObject = asset;
                    return;
                }
            }

            EditorUtility.RevealInFinder(fullPath);
        }

        private static GUIStyle GetPrimarySaveButtonStyle()
        {
            if (primarySaveBtnStyle == null)
            {
                primarySaveBtnStyle = new GUIStyle(EditorStyles.boldLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 12,
                    normal = { textColor = Color.white },
                    hover = { textColor = Color.white },
                    active = { textColor = new Color(0.92f, 0.92f, 0.92f) }
                };
            }
            return primarySaveBtnStyle;
        }
    }

    /// <summary>
    /// 面向编辑器/CI 脚本的启动配置辅助工具（与构建管线解耦）。
    /// </summary>
    public static class VFSBootConfigEditorUtility
    {
        /// <summary>
        /// 若 StreamingAssets/Nova/vfs_config.xml 尚不存在，则创建默认 Standalone 启动配置文件并返回 true；已存在则返回 false。
        /// </summary>
        public static bool EnsureDefaultBootConfigExists()
        {
            string path = VFSPaths.BootConfigFilePath;
            if (File.Exists(path))
                return false;

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, VFSBootConfig.CreateDefault().ToXmlString(), new UTF8Encoding(false));
            AssetDatabase.Refresh();
            return true;
        }
    }
}
