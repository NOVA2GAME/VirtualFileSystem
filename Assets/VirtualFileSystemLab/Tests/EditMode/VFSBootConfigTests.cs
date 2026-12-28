using System;
using System.IO;
using System.Text;
using NUnit.Framework;
using Nova.VFS.Editor;

namespace Nova.VFS.Tests.EditMode
{
    /// <summary>
    /// VFS v1.2.0 启动配置 XML 序列化、防呆解析、BOM 兼容、路径隔离与 RuntimeMonitor 状态机单元测试。
    /// </summary>
    [Category("Daily")]
    public sealed class VFSBootConfigTests
    {
        [TearDown]
        public void TearDown()
        {
            VFSPaths.TestBuildInRootOverride = null;
            VFSPaths.TestBootConfigPathOverride = null;
            VFSPaths.TestAppVersionOverride = null;
            VFSRuntimeMonitor.Shutdown();
        }

        [Test]
        public void Xml_RoundTrip_PreservesAllBootAndRuntimeFieldsAndUtf8NoBom()
        {
            var cfg = new VFSBootConfig
            {
                PlayMode = VFSPlayMode.WeakOnline,
                RemoteBaseUrl = "https://cdn.example.com/vfs/",
                AppendPlatformAndAppVersion = true,
                AutoLoadResidentShaders = false,
                WarmUpShaderVariants = false,
                MaxConcurrentDownloads = 8,
                LogLoadErrors = true,
                IdleUnloadDelaySeconds = 15.5f,
                EnableRuntimeMonitor = true
            };

            string xml = cfg.ToXmlString();
            Assert.IsFalse(xml.StartsWith("\uFEFF", StringComparison.Ordinal), "生成的 XML 不应含 UTF-8 BOM。");
            Assert.IsTrue(xml.Contains("<VFSConfig>"));
            Assert.IsTrue(xml.Contains("<Boot>"));
            Assert.IsTrue(xml.Contains("<Runtime>"));
            Assert.IsTrue(xml.Contains("<!--"), "生成的 XML 应包含人类可读的运维说明注释。");

            VFSBootConfig parsed = VFSBootConfig.ParseXml(xml, "test/vfs_config.xml");
            Assert.AreEqual(VFSPlayMode.WeakOnline, parsed.PlayMode);
            Assert.AreEqual("https://cdn.example.com/vfs/", parsed.RemoteBaseUrl);
            Assert.IsTrue(parsed.AppendPlatformAndAppVersion);
            Assert.IsFalse(parsed.AutoLoadResidentShaders);
            Assert.IsFalse(parsed.WarmUpShaderVariants);
            Assert.AreEqual(8, parsed.MaxConcurrentDownloads);
            Assert.IsTrue(parsed.LogLoadErrors);
            Assert.AreEqual(15.5f, parsed.IdleUnloadDelaySeconds, 0.001f);
            Assert.IsTrue(parsed.EnableRuntimeMonitor);
        }

        [Test]
        public void Standalone_PreservesRedundantRemoteFieldsInXml_AndDoesNotCreateRemoteSource()
        {
            var cfg = new VFSBootConfig
            {
                PlayMode = VFSPlayMode.Standalone,
                RemoteBaseUrl = "https://cdn.example.com/vfs",
                AppendPlatformAndAppVersion = false,
                MaxConcurrentDownloads = 6
            };

            string xml = cfg.ToXmlString();
            VFSBootConfig parsed = VFSBootConfig.ParseXml(xml, "test/standalone_redundant_remote.xml");

            Assert.AreEqual(VFSPlayMode.Standalone, parsed.PlayMode);
            Assert.AreEqual("https://cdn.example.com/vfs", parsed.RemoteBaseUrl);
            Assert.IsFalse(parsed.AppendPlatformAndAppVersion);
            Assert.AreEqual(6, parsed.MaxConcurrentDownloads);

            VFSInitOptions opts = parsed.ToInitOptions();
            Assert.AreEqual(VFSPlayMode.Standalone, opts.PlayMode);
            Assert.IsNull(opts.RemoteFileSource, "Standalone 模式下保留的远端冗余参数不应在运行期创建 RemoteFileSource。");
        }

        [Test]
        public void ParseXml_SupportsUtf8Bom_CaseInsensitiveValues_AndOptionalRuntimeDefaults()
        {
            const string xmlWithBom =
                "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                "<vfsconfig>\n" +
                "  <boot>\n" +
                "    <playmode>weakonline</playmode>\n" +
                "    <remotebaseurl>  http://127.0.0.1:8080/vfs/  </remotebaseurl>\n" +
                "    <appendplatformandappversion>FALSE</appendplatformandappversion>\n" +
                "    <autoloadresidentshaders>TRUE</autoloadresidentshaders>\n" +
                "    <warmupshadervariants>False</warmupshadervariants>\n" +
                "    <maxconcurrentdownloads>6</maxconcurrentdownloads>\n" +
                "  </boot>\n" +
                "</vfsconfig>";

            VFSBootConfig parsed = VFSBootConfig.ParseXml(xmlWithBom, "C:/Temp/vfs_config.xml");
            Assert.AreEqual(VFSPlayMode.WeakOnline, parsed.PlayMode);
            Assert.AreEqual("http://127.0.0.1:8080/vfs/", parsed.RemoteBaseUrl);
            Assert.IsFalse(parsed.AppendPlatformAndAppVersion);
            Assert.IsTrue(parsed.AutoLoadResidentShaders);
            Assert.IsFalse(parsed.WarmUpShaderVariants);
            Assert.AreEqual(6, parsed.MaxConcurrentDownloads);

            // 省略 <Runtime> 时应自动回落代码字段默认值
            Assert.AreEqual(VFSBootConfig.DefaultLogLoadErrors, parsed.LogLoadErrors);
            Assert.AreEqual(VFSBootConfig.DefaultIdleUnloadDelaySeconds, parsed.IdleUnloadDelaySeconds);
            Assert.AreEqual(VFSBootConfig.DefaultEnableRuntimeMonitor, parsed.EnableRuntimeMonitor);

            // ResetRuntimeDefaults 契约校验
            parsed.LogLoadErrors = true;
            parsed.IdleUnloadDelaySeconds = 30f;
            parsed.EnableRuntimeMonitor = true;
            parsed.ResetRuntimeDefaults();
            Assert.IsFalse(parsed.LogLoadErrors);
            Assert.AreEqual(0f, parsed.IdleUnloadDelaySeconds);
            Assert.IsFalse(parsed.EnableRuntimeMonitor);
        }

        [Test]
        public void ResolveEffectiveRemoteBaseUrl_AppendsPlatformAndAppVersionCorrectly()
        {
            var cfg = new VFSBootConfig
            {
                PlayMode = VFSPlayMode.WeakOnline,
                RemoteBaseUrl = "https://cdn.example.com/vfs///",
                AppendPlatformAndAppVersion = true
            };

            Assert.AreEqual(
                "https://cdn.example.com/vfs/Windows/2.3.4",
                cfg.ResolveEffectiveRemoteBaseUrl(VFSPlatform.Windows, "2.3.4"));

            cfg.AppendPlatformAndAppVersion = false;
            Assert.AreEqual(
                "https://cdn.example.com/vfs",
                cfg.ResolveEffectiveRemoteBaseUrl(VFSPlatform.Windows, "2.3.4"));
        }

        [Test]
        public void ParseXml_InvalidConfigs_FailLoudWithFilePathAndReason()
        {
            const string path = "D:/Build/StreamingAssets/Nova/vfs_config.xml";

            void AssertInvalid(string xml, string expectedKeyword)
            {
                var ex = Assert.Throws<InvalidDataException>(() => VFSBootConfig.ParseXml(xml, path));
                StringAssert.Contains(path, ex.Message, "异常信息必须包含配置文件路径以便排障。");
                if (!string.IsNullOrEmpty(expectedKeyword))
                    StringAssert.Contains(expectedKeyword, ex.Message);
            }

            // 1. 空内容
            AssertInvalid("   ", "为空");

            // 2. XML 语法错误（未闭合标签）
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode></VFSConfig>", "语法错误");

            // 3. 根节点错误
            AssertInvalid("<WrongRoot><Boot><PlayMode>Standalone</PlayMode></Boot></WrongRoot>", "VFSConfig");

            // 4. 缺少 <Boot>
            AssertInvalid("<VFSConfig><Runtime><LogLoadErrors>false</LogLoadErrors></Runtime></VFSConfig>", "Boot");

            // 5. 未知节点（拼写错误）
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode><PlayMod>Online</PlayMod></Boot></VFSConfig>", "PlayMod");
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode></Boot><Runtime><UnknownFlag>true</UnknownFlag></Runtime></VFSConfig>", "UnknownFlag");
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode></Boot><Extra/></VFSConfig>", "Extra");

            // 6. 重复节点
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode><PlayMode>Online</PlayMode></Boot></VFSConfig>", "重复");

            // 7. PlayMode 拼错 / 空值 / 纯数字
            AssertInvalid("<VFSConfig><Boot><PlayMode>WeakOnlie</PlayMode></Boot></VFSConfig>", "WeakOnlie");
            AssertInvalid("<VFSConfig><Boot><PlayMode></PlayMode></Boot></VFSConfig>", "不能为空");
            AssertInvalid("<VFSConfig><Boot><PlayMode>0</PlayMode></Boot></VFSConfig>", "不允许填数字");

            // 8. 联网模式缺少 URL 或非 http/https URL
            AssertInvalid("<VFSConfig><Boot><PlayMode>WeakOnline</PlayMode><RemoteBaseUrl></RemoteBaseUrl></Boot></VFSConfig>", "RemoteBaseUrl");
            AssertInvalid("<VFSConfig><Boot><PlayMode>Online</PlayMode><RemoteBaseUrl>ftp://cdn.example.com/vfs</RemoteBaseUrl></Boot></VFSConfig>", "http://");

            // 9. 数值越界 / 非法布尔值
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode><MaxConcurrentDownloads>0</MaxConcurrentDownloads></Boot></VFSConfig>", "MaxConcurrentDownloads");
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode><AutoLoadResidentShaders>yes</AutoLoadResidentShaders></Boot></VFSConfig>", "布尔值");
            AssertInvalid("<VFSConfig><Boot><PlayMode>Standalone</PlayMode></Boot><Runtime><IdleUnloadDelaySeconds>-1</IdleUnloadDelaySeconds></Runtime></VFSConfig>", "IdleUnloadDelaySeconds");

            // 10. 不允许属性或嵌套子元素
            AssertInvalid("<VFSConfig version=\"1\"><Boot><PlayMode>Standalone</PlayMode></Boot></VFSConfig>", "属性");
            AssertInvalid("<VFSConfig><Boot><PlayMode><Nested>Standalone</Nested></PlayMode></Boot></VFSConfig>", "子元素");
        }

        [Test]
        public void BootConfigPath_IsSiblingOfBuildInPlatformDirectory_AndSurvivesClearBuildIn()
        {
            string tempNovaRoot = Path.Combine(Path.GetTempPath(), "NovaVFS_PathIsolate_" + Guid.NewGuid().ToString("N"), "Nova");
            string platformDir = Path.Combine(tempNovaRoot, VFSPaths.PlatformFolderName);
            string configPath = Path.Combine(tempNovaRoot, VFSPaths.BootConfigFileName);

            try
            {
                Directory.CreateDirectory(platformDir);
                File.WriteAllText(Path.Combine(platformDir, VFSPaths.VersionFileName), "1.0.0", new UTF8Encoding(false));
                File.WriteAllText(configPath, VFSBootConfig.CreateDefault().ToXmlString(), new UTF8Encoding(false));

                // 验证默认路径结构确实与平台随包目录平级
                string defaultConfigDir = Path.GetFullPath(Path.GetDirectoryName(VFSPaths.BootConfigFilePath));
                string defaultBuildInParent = Path.GetFullPath(Path.GetDirectoryName(VFSPaths.BuildInRootDirectory));
                Assert.AreEqual(defaultBuildInParent, defaultConfigDir, "vfs_config.xml 必须与 StreamingAssets/Nova/{Platform} 平级隔离。");

                // 模拟清空随包目录，验证配置文件完好保留
                VFSPaths.TestBuildInRootOverride = platformDir;
                VFSPaths.TestBootConfigPathOverride = configPath;
                VFSDeploymentUtility.ClearBuildInDirectory();

                Assert.IsFalse(Directory.Exists(platformDir), "平台随包目录应被清空。");
                Assert.IsTrue(File.Exists(configPath), "清空随包目录绝不能误删 vfs_config.xml。");
            }
            finally
            {
                VFSPaths.TestBuildInRootOverride = null;
                VFSPaths.TestBootConfigPathOverride = null;
                string tempParent = Path.GetDirectoryName(tempNovaRoot);
                if (!string.IsNullOrEmpty(tempParent) && Directory.Exists(tempParent))
                    Directory.Delete(tempParent, recursive: true);
            }
        }

        [Test]
        public void RuntimeMonitor_StateMachine_NoHotkey_EnableExpandCollapseDisable()
        {
            VFSRuntimeMonitor.Shutdown();
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);

            // 启用后默认处于顶部悬浮标题条（收起态）
            VFSRuntimeMonitor.SetEnabled(true);
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);
            Assert.IsFalse(VFSRuntimeMonitor.IsVisible);

            // 点击标题条 / Show 展开大窗
            VFSRuntimeMonitor.Show();
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsTrue(VFSRuntimeMonitor.IsExpanded);
            Assert.IsTrue(VFSRuntimeMonitor.IsVisible);

            // Hide 折叠回顶部标题条（仍保持 Enabled）
            VFSRuntimeMonitor.Hide();
            Assert.IsTrue(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);

            // Toggle 在展开与收起之间切换
            VFSRuntimeMonitor.Toggle();
            Assert.IsTrue(VFSRuntimeMonitor.IsExpanded);
            VFSRuntimeMonitor.Toggle();
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);

            // SetEnabled(false) 彻底关闭
            VFSRuntimeMonitor.SetEnabled(false);
            Assert.IsFalse(VFSRuntimeMonitor.IsEnabled);
            Assert.IsFalse(VFSRuntimeMonitor.IsExpanded);
        }
    }
}
