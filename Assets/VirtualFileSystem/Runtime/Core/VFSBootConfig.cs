using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using Cysharp.Threading.Tasks;
using UnityEngine.Networking;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 启动配置数据模型（对应 StreamingAssets/Nova/vfs_config.xml）：
    /// - Boot 区：启动底层不可变参数（修改后须重启应用或 Shutdown 后重新初始化生效），在编辑器「启动配置」面板公开编辑；
    /// - Runtime 区：运行期动态参数的启动默认值（不在编辑器面板公开，保存时直接输出代码默认值；运行期可通过 VFS API 动态覆盖）。
    /// </summary>
    internal sealed class VFSBootConfig
    {
        public const string RootElementName = "VFSConfig";
        public const string BootElementName = "Boot";
        public const string RuntimeElementName = "Runtime";

        public const bool DefaultAppendPlatformAndAppVersion = true;
        public const bool DefaultAutoLoadResidentShaders = true;
        public const bool DefaultWarmUpShaderVariants = true;
        public const int DefaultMaxConcurrentDownloads = 4;

        public const bool DefaultLogLoadErrors = false;
        public const float DefaultIdleUnloadDelaySeconds = 0f;
        public const bool DefaultEnableRuntimeMonitor = false;

        // ==================== 启动底层不可变参数（Boot） ====================
        public VFSPlayMode PlayMode { get; set; } = VFSPlayMode.Standalone;
        public string RemoteBaseUrl { get; set; } = string.Empty;
        public bool AppendPlatformAndAppVersion { get; set; } = DefaultAppendPlatformAndAppVersion;
        public bool AutoLoadResidentShaders { get; set; } = DefaultAutoLoadResidentShaders;
        public bool WarmUpShaderVariants { get; set; } = DefaultWarmUpShaderVariants;
        public int MaxConcurrentDownloads { get; set; } = DefaultMaxConcurrentDownloads;

        // ==================== 运行期可调参数初始默认值（Runtime） ====================
        public bool LogLoadErrors { get; set; } = DefaultLogLoadErrors;
        public float IdleUnloadDelaySeconds { get; set; } = DefaultIdleUnloadDelaySeconds;
        public bool EnableRuntimeMonitor { get; set; } = DefaultEnableRuntimeMonitor;

        private sealed class Utf8StringWriter : StringWriter
        {
            public Utf8StringWriter(StringBuilder sb) : base(sb) { }
            public override Encoding Encoding => new UTF8Encoding(false);
        }

        public static VFSBootConfig CreateDefault() => new VFSBootConfig();

        public VFSBootConfig Clone()
        {
            return new VFSBootConfig
            {
                PlayMode = PlayMode,
                RemoteBaseUrl = RemoteBaseUrl ?? string.Empty,
                AppendPlatformAndAppVersion = AppendPlatformAndAppVersion,
                AutoLoadResidentShaders = AutoLoadResidentShaders,
                WarmUpShaderVariants = WarmUpShaderVariants,
                MaxConcurrentDownloads = MaxConcurrentDownloads,
                LogLoadErrors = LogLoadErrors,
                IdleUnloadDelaySeconds = IdleUnloadDelaySeconds,
                EnableRuntimeMonitor = EnableRuntimeMonitor
            };
        }

        /// <summary>
        /// 重置运行期参数为代码字段默认值（供编辑器面板保存时按契约输出）。
        /// </summary>
        public void ResetRuntimeDefaults()
        {
            LogLoadErrors = DefaultLogLoadErrors;
            IdleUnloadDelaySeconds = DefaultIdleUnloadDelaySeconds;
            EnableRuntimeMonitor = DefaultEnableRuntimeMonitor;
        }

        /// <summary>
        /// 校验配置合法性；发现任何非法项即抛出带路径与原因的明确异常（Fail-Loud）。
        /// </summary>
        public void Validate(string sourcePath = null)
        {
            string location = FormatLocation(sourcePath);

            if (!Enum.IsDefined(typeof(VFSPlayMode), PlayMode))
                throw new InvalidDataException($"VFS 启动配置非法{location}：PlayMode 值无效（'{PlayMode}'），允许值：Standalone / WeakOnline / Online。");

            if (MaxConcurrentDownloads < 1)
                throw new InvalidDataException($"VFS 启动配置非法{location}：MaxConcurrentDownloads 必须大于等于 1（当前值：{MaxConcurrentDownloads}）。");

            if (float.IsNaN(IdleUnloadDelaySeconds) || float.IsInfinity(IdleUnloadDelaySeconds) || IdleUnloadDelaySeconds < 0f)
                throw new InvalidDataException($"VFS 启动配置非法{location}：IdleUnloadDelaySeconds 必须为大于等于 0 的有限数值（当前值：{IdleUnloadDelaySeconds}）。");

            if (PlayMode != VFSPlayMode.Standalone)
            {
                string trimmedUrl = (RemoteBaseUrl ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmedUrl))
                    throw new InvalidDataException($"VFS 启动配置非法{location}：PlayMode 为 {PlayMode} 时必须配置 RemoteBaseUrl。");

                if (!IsValidHttpUrl(trimmedUrl))
                    throw new InvalidDataException($"VFS 启动配置非法{location}：RemoteBaseUrl 不是有效的 http:// 或 https:// 地址（当前值：'{trimmedUrl}'）。");
            }
        }

        public static bool IsValidHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri) &&
                   (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
                   !string.IsNullOrEmpty(uri.Host);
        }

        public string ResolveEffectiveRemoteBaseUrl(VFSPlatform? platform = null, string appVersion = null)
        {
            string trimmed = (RemoteBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed))
                return string.Empty;

            if (!AppendPlatformAndAppVersion)
                return trimmed;

            string relative = VFSPaths.GetRemoteAppRootRelativePath(platform, appVersion);
            return $"{trimmed}/{relative}";
        }

        public VFSInitOptions ToInitOptions(Func<VFSDownloadHandle, UniTask> onWeakOnlineUpdateAsync = null, string sourcePath = null)
        {
            Validate(sourcePath);

            IRemoteFileSource remoteSource = null;
            if (PlayMode != VFSPlayMode.Standalone)
            {
                string effectiveUrl = ResolveEffectiveRemoteBaseUrl();
                remoteSource = new HttpRemoteFileSource(effectiveUrl, maxConcurrentDownloads: MaxConcurrentDownloads);
            }

            return new VFSInitOptions
            {
                PlayMode = PlayMode,
                RemoteFileSource = remoteSource,
                OnWeakOnlineUpdateAsync = onWeakOnlineUpdateAsync,
                AutoLoadResidentShaders = AutoLoadResidentShaders,
                WarmUpShaderVariants = WarmUpShaderVariants,
                MaxConcurrentDownloads = MaxConcurrentDownloads,
                LogLoadErrors = LogLoadErrors,
                IdleUnloadDelaySeconds = IdleUnloadDelaySeconds,
                EnableRuntimeMonitor = EnableRuntimeMonitor
            };
        }

        /// <summary>
        /// 序列化为带缩进与运维说明注释的 UTF-8 无 BOM XML 文本。
        /// </summary>
        public string ToXmlString()
        {
            var sb = new StringBuilder(1024);
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                NewLineChars = "\n",
                Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = false
            };

            using (var sw = new Utf8StringWriter(sb))
            using (XmlWriter writer = XmlWriter.Create(sw, settings))
            {
                writer.WriteStartDocument();
                writer.WriteComment(" Nova VFS 启动配置文件（StreamingAssets/Nova/vfs_config.xml） ");
                writer.WriteStartElement(RootElementName);

                writer.WriteComment(" 启动底层参数：修改后需重启应用（或 Shutdown 后重新 InitAsync）生效 ");
                writer.WriteComment(" PlayMode 可选值：Standalone（纯离线） / WeakOnline（启动全量热更落盘并更新 version.txt 后离线） / Online（强联网按需下载，不覆写离线 version.txt） ");
                writer.WriteStartElement(BootElementName);
                writer.WriteElementString("PlayMode", PlayMode.ToString());
                writer.WriteElementString("RemoteBaseUrl", (RemoteBaseUrl ?? string.Empty).Trim());
                writer.WriteElementString("AppendPlatformAndAppVersion", AppendPlatformAndAppVersion ? "true" : "false");
                writer.WriteElementString("AutoLoadResidentShaders", AutoLoadResidentShaders ? "true" : "false");
                writer.WriteElementString("WarmUpShaderVariants", WarmUpShaderVariants ? "true" : "false");
                writer.WriteElementString("MaxConcurrentDownloads", MaxConcurrentDownloads.ToString(CultureInfo.InvariantCulture));
                writer.WriteEndElement();

                writer.WriteComment(" 运行期默认参数：启动时作为初始值生效，运行期可通过 VFS API 动态修改 ");
                writer.WriteStartElement(RuntimeElementName);
                writer.WriteElementString("LogLoadErrors", LogLoadErrors ? "true" : "false");
                writer.WriteElementString("IdleUnloadDelaySeconds", IdleUnloadDelaySeconds.ToString("0.###", CultureInfo.InvariantCulture));
                writer.WriteElementString("EnableRuntimeMonitor", EnableRuntimeMonitor ? "true" : "false");
                writer.WriteEndElement();

                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        /// <summary>
        /// 从 XML 文本严格解析 VFS 启动配置（自动兼容 UTF-8 BOM；语法错误、未知节点、重复节点、非法枚举/数值或联网空 URL 均抛出明确异常）。
        /// </summary>
        public static VFSBootConfig ParseXml(string xmlText, string sourcePath = null)
        {
            string location = FormatLocation(sourcePath);

            if (string.IsNullOrWhiteSpace(xmlText))
                throw new InvalidDataException($"VFS 启动配置文件内容为空{location}。");

            string cleaned = xmlText.TrimStart('\uFEFF').Trim();
            if (string.IsNullOrEmpty(cleaned))
                throw new InvalidDataException($"VFS 启动配置文件内容为空{location}。");

            var doc = new XmlDocument();
            var readerSettings = new XmlReaderSettings
            {
                IgnoreComments = true,
                IgnoreWhitespace = true,
                DtdProcessing = DtdProcessing.Prohibit
            };

            try
            {
                using (var sr = new StringReader(cleaned))
                using (XmlReader reader = XmlReader.Create(sr, readerSettings))
                {
                    doc.Load(reader);
                }
            }
            catch (XmlException ex)
            {
                throw new InvalidDataException(
                    $"VFS 启动配置 XML 语法错误{location}（第 {ex.LineNumber} 行，第 {ex.LinePosition} 列）：{ex.Message}",
                    ex);
            }

            XmlElement root = doc.DocumentElement;
            if (root == null || !string.Equals(root.Name, RootElementName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"VFS 启动配置根节点无效{location}：期望 <{RootElementName}>，实际为 <{root?.Name ?? "null"}>。");
            }

            RejectUnexpectedAttributes(root, location);

            XmlElement bootElem = null;
            XmlElement runtimeElem = null;

            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element)
                {
                    if (child.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(child.Value))
                        throw new InvalidDataException($"VFS 启动配置非法{location}：<{RootElementName}> 下不允许裸文本 '{child.Value.Trim()}'。");
                    continue;
                }

                var elem = (XmlElement)child;
                if (string.Equals(elem.Name, BootElementName, StringComparison.OrdinalIgnoreCase))
                {
                    if (bootElem != null)
                        throw new InvalidDataException($"VFS 启动配置非法{location}：节点 <{BootElementName}> 重复出现。");
                    bootElem = elem;
                }
                else if (string.Equals(elem.Name, RuntimeElementName, StringComparison.OrdinalIgnoreCase))
                {
                    if (runtimeElem != null)
                        throw new InvalidDataException($"VFS 启动配置非法{location}：节点 <{RuntimeElementName}> 重复出现。");
                    runtimeElem = elem;
                }
                else
                {
                    throw new InvalidDataException($"VFS 启动配置包含未知节点{location}：<{elem.Name}>（仅允许 <{BootElementName}> 与 <{RuntimeElementName}>）。");
                }
            }

            if (bootElem == null)
                throw new InvalidDataException($"VFS 启动配置缺少必填节点 <{BootElementName}>{location}。");

            var config = new VFSBootConfig();
            ParseBootSection(bootElem, config, location);

            if (runtimeElem != null)
                ParseRuntimeSection(runtimeElem, config, location);

            config.Validate(sourcePath);
            return config;
        }

        private static void ParseBootSection(XmlElement bootElem, VFSBootConfig config, string location)
        {
            RejectUnexpectedAttributes(bootElem, location);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (XmlNode child in bootElem.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element)
                {
                    if (child.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(child.Value))
                        throw new InvalidDataException($"VFS 启动配置非法{location}：<{BootElementName}> 下不允许裸文本 '{child.Value.Trim()}'。");
                    continue;
                }

                var elem = (XmlElement)child;
                EnsureLeafElement(elem, location);

                if (!seen.Add(elem.Name))
                    throw new InvalidDataException($"VFS 启动配置非法{location}：<{BootElementName}> 中节点 <{elem.Name}> 重复出现。");

                string rawValue = (elem.InnerText ?? string.Empty).Trim();

                if (string.Equals(elem.Name, "PlayMode", StringComparison.OrdinalIgnoreCase))
                {
                    config.PlayMode = ParsePlayMode(rawValue, location);
                }
                else if (string.Equals(elem.Name, "RemoteBaseUrl", StringComparison.OrdinalIgnoreCase))
                {
                    config.RemoteBaseUrl = rawValue;
                }
                else if (string.Equals(elem.Name, "AppendPlatformAndAppVersion", StringComparison.OrdinalIgnoreCase))
                {
                    config.AppendPlatformAndAppVersion = ParseStrictBool(rawValue, "AppendPlatformAndAppVersion", location);
                }
                else if (string.Equals(elem.Name, "AutoLoadResidentShaders", StringComparison.OrdinalIgnoreCase))
                {
                    config.AutoLoadResidentShaders = ParseStrictBool(rawValue, "AutoLoadResidentShaders", location);
                }
                else if (string.Equals(elem.Name, "WarmUpShaderVariants", StringComparison.OrdinalIgnoreCase))
                {
                    config.WarmUpShaderVariants = ParseStrictBool(rawValue, "WarmUpShaderVariants", location);
                }
                else if (string.Equals(elem.Name, "MaxConcurrentDownloads", StringComparison.OrdinalIgnoreCase))
                {
                    config.MaxConcurrentDownloads = ParseStrictInt(rawValue, "MaxConcurrentDownloads", location);
                }
                else
                {
                    throw new InvalidDataException($"VFS 启动配置包含未知字段{location}：<{BootElementName}>/<{elem.Name}>。");
                }
            }

            if (!seen.Contains("PlayMode"))
                throw new InvalidDataException($"VFS 启动配置缺少必填字段 <PlayMode>{location}。");
        }

        private static void ParseRuntimeSection(XmlElement runtimeElem, VFSBootConfig config, string location)
        {
            RejectUnexpectedAttributes(runtimeElem, location);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (XmlNode child in runtimeElem.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element)
                {
                    if (child.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(child.Value))
                        throw new InvalidDataException($"VFS 启动配置非法{location}：<{RuntimeElementName}> 下不允许裸文本 '{child.Value.Trim()}'。");
                    continue;
                }

                var elem = (XmlElement)child;
                EnsureLeafElement(elem, location);

                if (!seen.Add(elem.Name))
                    throw new InvalidDataException($"VFS 启动配置非法{location}：<{RuntimeElementName}> 中节点 <{elem.Name}> 重复出现。");

                string rawValue = (elem.InnerText ?? string.Empty).Trim();

                if (string.Equals(elem.Name, "LogLoadErrors", StringComparison.OrdinalIgnoreCase))
                {
                    config.LogLoadErrors = ParseStrictBool(rawValue, "LogLoadErrors", location);
                }
                else if (string.Equals(elem.Name, "IdleUnloadDelaySeconds", StringComparison.OrdinalIgnoreCase))
                {
                    config.IdleUnloadDelaySeconds = ParseStrictFloat(rawValue, "IdleUnloadDelaySeconds", location);
                }
                else if (string.Equals(elem.Name, "EnableRuntimeMonitor", StringComparison.OrdinalIgnoreCase))
                {
                    config.EnableRuntimeMonitor = ParseStrictBool(rawValue, "EnableRuntimeMonitor", location);
                }
                else
                {
                    throw new InvalidDataException($"VFS 启动配置包含未知字段{location}：<{RuntimeElementName}>/<{elem.Name}>。");
                }
            }
        }

        private static void RejectUnexpectedAttributes(XmlElement elem, string location)
        {
            if (elem.Attributes != null && elem.Attributes.Count > 0)
            {
                throw new InvalidDataException(
                    $"VFS 启动配置非法{location}：节点 <{elem.Name}> 不支持属性 '{elem.Attributes[0].Name}'，请使用子元素配置。");
            }
        }

        private static void EnsureLeafElement(XmlElement elem, string location)
        {
            RejectUnexpectedAttributes(elem, location);
            foreach (XmlNode child in elem.ChildNodes)
            {
                if (child.NodeType == XmlNodeType.Element)
                {
                    throw new InvalidDataException(
                        $"VFS 启动配置非法{location}：字段节点 <{elem.Name}> 下不允许嵌套子元素 <{child.Name}>。");
                }
            }
        }

        private static VFSPlayMode ParsePlayMode(string rawValue, string location)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
                throw new InvalidDataException($"VFS 启动配置非法{location}：PlayMode 不能为空，允许值：Standalone / WeakOnline / Online。");

            // 禁止纯数字枚举值（防止 0/1/2 或越界整数绕过可读名称校验）
            if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException($"VFS 启动配置非法{location}：PlayMode 不允许填数字 '{rawValue}'，请使用名称：Standalone / WeakOnline / Online。");

            if (!Enum.TryParse(rawValue, ignoreCase: true, out VFSPlayMode mode) ||
                !Enum.IsDefined(typeof(VFSPlayMode), mode))
            {
                throw new InvalidDataException($"VFS 启动配置非法{location}：未知的 PlayMode '{rawValue}'，允许值：Standalone / WeakOnline / Online。");
            }

            return mode;
        }

        private static bool ParseStrictBool(string rawValue, string fieldName, string location)
        {
            if (string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(rawValue, "false", StringComparison.OrdinalIgnoreCase))
                return false;

            throw new InvalidDataException($"VFS 启动配置非法{location}：字段 <{fieldName}> 的值 '{rawValue}' 不是有效的布尔值（允许 true / false）。");
        }

        private static int ParseStrictInt(string rawValue, string fieldName, string location)
        {
            if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                throw new InvalidDataException($"VFS 启动配置非法{location}：字段 <{fieldName}> 的值 '{rawValue}' 不是有效的整数。");
            return parsed;
        }

        private static float ParseStrictFloat(string rawValue, string fieldName, string location)
        {
            if (!float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ||
                float.IsNaN(parsed) ||
                float.IsInfinity(parsed))
            {
                throw new InvalidDataException($"VFS 启动配置非法{location}：字段 <{fieldName}> 的值 '{rawValue}' 不是有效的数值。");
            }
            return parsed;
        }

        private static string FormatLocation(string sourcePath) =>
            string.IsNullOrWhiteSpace(sourcePath) ? string.Empty : $"（文件：{sourcePath}）";
    }

    /// <summary>
    /// 全平台 VFS 启动配置文件异步加载器（Windows/macOS/Linux/iOS/Editor 直读文件；Android/WebGL 通过 UnityWebRequest 异步读取）。
    /// </summary>
    internal static class VFSBootConfigLoader
    {
        public static async UniTask<VFSBootConfig> LoadAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            string configPath = VFSPaths.BootConfigFilePath;

#if (UNITY_ANDROID || UNITY_WEBGL) && !UNITY_EDITOR
            if (string.IsNullOrEmpty(VFSPaths.TestBootConfigPathOverride))
            {
                string text = await ReadTextViaWebRequestAsync(configPath, ct);
                return VFSBootConfig.ParseXml(text, configPath);
            }
#endif

            if (!File.Exists(configPath))
            {
                throw new FileNotFoundException(
                    $"未找到 VFS 启动配置文件：{configPath}。请在 Unity 编辑器「VFS > 虚拟文件系统」工具栏打开「构建与分析 > 启动配置」生成并保存配置文件。",
                    configPath);
            }

            string xmlText = File.ReadAllText(configPath, Encoding.UTF8);
            ct.ThrowIfCancellationRequested();
            await UniTask.CompletedTask;
            return VFSBootConfig.ParseXml(xmlText, configPath);
        }

#if (UNITY_ANDROID || UNITY_WEBGL) && !UNITY_EDITOR
        private static async UniTask<string> ReadTextViaWebRequestAsync(string configPath, CancellationToken ct)
        {
            string url = configPath.Contains("://") ? configPath : ("file://" + configPath);
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                await request.SendWebRequest().WithCancellation(ct);
                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (request.responseCode == 404 ||
                        (!string.IsNullOrEmpty(request.error) &&
                         (request.error.IndexOf("404", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          request.error.IndexOf("Not Found", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          request.error.IndexOf("FileNotFoundException", StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        throw new FileNotFoundException(
                            $"未找到 VFS 启动配置文件：{configPath}（{request.error}）。",
                            configPath);
                    }

                    throw new IOException($"读取 VFS 启动配置文件失败（{configPath}，HTTP {request.responseCode}）：{request.error}");
                }

                byte[] data = request.downloadHandler.data;
                if (data == null || data.Length == 0)
                    return string.Empty;

                return Encoding.UTF8.GetString(data);
            }
        }
#endif
    }
}
