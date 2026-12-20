using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    /// <summary>
    /// 远端文件源接口（基于 UniTask）。
    /// 业务层可直接使用内置 HttpRemoteFileSource，或按自身 CDN/认证/私有协议实现此接口。
    /// </summary>
    public interface IRemoteFileSource
    {
        /// <summary>
        /// 当前远端是否支持 HTTP Range / 断点续传：
        /// true = 方案 B（暂停保留 .download 断点续传）；false = 方案 A（暂停丢弃未完成整包，恢复从 0 重下）。
        /// </summary>
        bool SupportsRangeResume { get; }

        /// <summary>
        /// 获取远端当前生效版本号字符串（如 "1.2.0" 或 "1.2.0_release"）。
        /// </summary>
        UniTask<string> GetRemoteVersionAsync(CancellationToken ct = default);

        /// <summary>
        /// 获取指定版本的清单 MD5 哈希（32 位十六进制）。
        /// </summary>
        UniTask<string> GetManifestHashAsync(VFSVersion version, CancellationToken ct = default);

        /// <summary>
        /// 下载指定版本的二进制清单字节。
        /// </summary>
        UniTask<byte[]> DownloadManifestAsync(VFSVersion version, CancellationToken ct = default);

        /// <summary>
        /// 下载资源包到 VFS 指定的临时路径 tempSavePath。
        /// 实现方在返回成功前必须关闭文件句柄；progress 回调累计已写入的字节数。
        /// </summary>
        UniTask DownloadPackageAsync(
            VFSPackageInfo package,
            string tempSavePath,
            IProgress<ulong> downloadedBytesProgress = null,
            CancellationToken ct = default);
    }
}
