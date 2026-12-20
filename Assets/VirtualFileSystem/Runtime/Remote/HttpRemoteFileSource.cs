using System;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.Networking;

namespace Nova.VFS
{
    /// <summary>
    /// 基于 UnityWebRequest 的内置 HTTP 远端文件源：
    /// - 默认按方案 B（HTTP Range 分块断点续传，暂停/断网保留 .download 已落盘分块）；
    /// - 自动探测远端能力：若服务端不支持 Range（返回 HTTP 200），自动降级为方案 A（DownloadHandlerFile 流式写盘、恒定低内存，暂停立刻中止并丢弃未完成临时文件）。
    /// </summary>
    public class HttpRemoteFileSource : IRemoteFileSource
    {
        private sealed class RangeNotSupportedFallbackException : Exception
        {
        }

        /// <summary>
        /// 带硬字节上限的 Range 分块下载处理器：
        /// 当远端忽略 Range 头直接返回 HTTP 200 完整大文件时，在收到响应头或首个越界分片时立即中止传输，
        /// 将单次 Range 探测的内存占用严格封顶在期望分块长度以内，避免大包 OOM。
        /// </summary>
        private sealed class BoundedRangeDownloadHandler : DownloadHandlerScript
        {
            private readonly ulong maxAllowedBytes;
            private readonly MemoryStream buffer;

            public bool ExceededLimit { get; private set; }

            public BoundedRangeDownloadHandler(ulong maxAllowedBytes)
                : base(new byte[64 * 1024])
            {
                this.maxAllowedBytes = maxAllowedBytes;
                int initialCap = (int)Math.Min(maxAllowedBytes, 64UL * 1024UL);
                buffer = new MemoryStream(Math.Max(0, initialCap));
            }

            protected override void ReceiveContentLengthHeader(ulong contentLength)
            {
                if (contentLength > maxAllowedBytes)
                    ExceededLimit = true;
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (ExceededLimit)
                    return false;

                if (data == null || dataLength <= 0)
                    return true;

                ulong nextLen = (ulong)buffer.Length + (ulong)dataLength;
                if (nextLen > maxAllowedBytes)
                {
                    ExceededLimit = true;
                    return false;
                }

                buffer.Write(data, 0, dataLength);
                return true;
            }

            protected override byte[] GetData()
            {
                return buffer.ToArray();
            }

            public new void Dispose()
            {
                buffer.Dispose();
                base.Dispose();
            }
        }

        private readonly SemaphoreSlim concurrencyGate;
        private readonly int chunkSizeBytes;
        private readonly int maxRetries;
        private readonly float retryBaseDelaySeconds;
        private readonly int requestTimeoutSeconds;

        // 0 = 未知（默认尝试 Range）；1 = 确认支持 HTTP 206 Range；-1 = 确认不支持，自动降级整包流式下载
        private int rangeSupportState;

        public string BaseUrl { get; }
        public bool SupportsRangeResume => rangeSupportState >= 0;

        public HttpRemoteFileSource(
            string baseUrl,
            int maxConcurrentDownloads = 4,
            int chunkSizeBytes = 5 * 1024 * 1024,
            int maxRetries = 3,
            float retryBaseDelaySeconds = 0.5f,
            int requestTimeoutSeconds = 30)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("远端根地址不能为空。", nameof(baseUrl));
            if (maxConcurrentDownloads < 1)
                throw new ArgumentOutOfRangeException(nameof(maxConcurrentDownloads));
            if (chunkSizeBytes < 1024)
                throw new ArgumentOutOfRangeException(nameof(chunkSizeBytes));

            BaseUrl = baseUrl.TrimEnd('/');
            concurrencyGate = new SemaphoreSlim(maxConcurrentDownloads, maxConcurrentDownloads);
            this.chunkSizeBytes = chunkSizeBytes;
            this.maxRetries = Math.Max(0, maxRetries);
            this.retryBaseDelaySeconds = Math.Max(0.1f, retryBaseDelaySeconds);
            this.requestTimeoutSeconds = Math.Max(0, requestTimeoutSeconds);
        }

        public async UniTask<string> GetRemoteVersionAsync(CancellationToken ct = default)
        {
            string url = AppendCacheBuster(BuildUrl(BuildVersionRelativePath()));
            byte[] data = await DownloadBytesWithRetryAsync(url, ct, noCache: true);
            return Encoding.UTF8.GetString(data).Trim().TrimStart('\uFEFF');
        }

        public async UniTask<string> GetManifestHashAsync(VFSVersion version, CancellationToken ct = default)
        {
            byte[] data = await DownloadBytesWithRetryAsync(BuildUrl(BuildManifestHashRelativePath(version)), ct);
            return Encoding.UTF8.GetString(data).Trim().TrimStart('\uFEFF');
        }

        public UniTask<byte[]> DownloadManifestAsync(VFSVersion version, CancellationToken ct = default)
        {
            return DownloadBytesWithRetryAsync(BuildUrl(BuildManifestRelativePath(version)), ct);
        }

        public async UniTask DownloadPackageAsync(
            VFSPackageInfo package,
            string tempSavePath,
            IProgress<ulong> downloadedBytesProgress = null,
            CancellationToken ct = default)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (string.IsNullOrWhiteSpace(tempSavePath))
                throw new ArgumentException("临时保存路径不能为空。", nameof(tempSavePath));

            string parentDir = Path.GetDirectoryName(tempSavePath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            string url = BuildUrl(BuildPackageRelativePath(package));
            await concurrencyGate.WaitAsync(ct);
            try
            {
                if (rangeSupportState < 0)
                {
                    await DownloadFullFileStreamingWithRetryAsync(url, package.Size, tempSavePath, downloadedBytesProgress, ct);
                }
                else
                {
                    await DownloadChunkedResumeAsync(url, package.Size, tempSavePath, downloadedBytesProgress, ct);
                }
            }
            finally
            {
                concurrencyGate.Release();
            }
        }

        protected virtual string BuildVersionRelativePath() => VFSPaths.GetRemoteVersionRelativePath();
        protected virtual string BuildManifestHashRelativePath(VFSVersion version) => VFSPaths.GetRemoteManifestHashRelativePath(version);
        protected virtual string BuildManifestRelativePath(VFSVersion version) => VFSPaths.GetRemoteManifestBinaryRelativePath(version);
        protected virtual string BuildPackageRelativePath(VFSPackageInfo package) => VFSPaths.GetRemotePackageRelativePath(package.FileName);

        protected virtual UnityWebRequest CreateGetRequest(string url)
        {
            UnityWebRequest request = UnityWebRequest.Get(url);
            if (requestTimeoutSeconds > 0)
                request.timeout = requestTimeoutSeconds;
            return request;
        }

        protected virtual UnityWebRequest CreateRangeRequest(string url, ulong firstByte, ulong lastByte)
        {
            UnityWebRequest request = CreateGetRequest(url);
            request.SetRequestHeader("Range", $"bytes={firstByte}-{lastByte}");
            return request;
        }

        protected virtual UnityWebRequest CreateStreamingFileRequest(string url, string savePath)
        {
            var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET);
            request.downloadHandler = new DownloadHandlerFile(savePath)
            {
                removeFileOnAbort = true
            };
            if (requestTimeoutSeconds > 0)
                request.timeout = requestTimeoutSeconds;
            return request;
        }

        protected virtual string BuildUrl(string relativePath)
        {
            return $"{BaseUrl}/{relativePath.TrimStart('/')}";
        }

        private static string AppendCacheBuster(string url)
        {
            long stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            char sep = url.IndexOf('?') >= 0 ? '&' : '?';
            return $"{url}{sep}t={stamp}";
        }

        private async UniTask<byte[]> DownloadBytesWithRetryAsync(string url, CancellationToken ct, bool noCache = false)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using (UnityWebRequest request = CreateGetRequest(url))
                    {
                        if (noCache)
                        {
                            request.SetRequestHeader("Cache-Control", "no-cache, no-store");
                            request.SetRequestHeader("Pragma", "no-cache");
                        }

                        await request.SendWebRequest().WithCancellation(ct);
                        if (request.result != UnityWebRequest.Result.Success)
                            throw new IOException($"HTTP 请求失败 ({request.responseCode}): {url} - {request.error}");

                        return request.downloadHandler.data ?? Array.Empty<byte>();
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < maxRetries)
                    {
                        float delay = retryBaseDelaySeconds * (1 << Math.Min(attempt, 5));
                        await UniTask.Delay(TimeSpan.FromSeconds(delay), ignoreTimeScale: true, cancellationToken: ct);
                    }
                }
            }

            throw new IOException($"下载失败（已重试 {maxRetries} 次）: {url}", lastError);
        }

        /// <summary>
        /// 方案 B：HTTP Range 分块断点续传（暂停/取消立即中止当前未落盘分块，已落盘的 .download 断点完整保留）。
        /// 若远端不支持 Range（返回 HTTP 200），自动标记降级为方案 A 流式整包下载。
        /// </summary>
        private async UniTask DownloadChunkedResumeAsync(
            string url,
            ulong totalSize,
            string tempSavePath,
            IProgress<ulong> downloadedBytesProgress,
            CancellationToken ct)
        {
            if (totalSize == 0)
            {
                File.WriteAllBytes(tempSavePath, Array.Empty<byte>());
                downloadedBytesProgress?.Report(0);
                return;
            }

            ulong downloaded = 0;
            if (File.Exists(tempSavePath))
            {
                ulong existingLength = (ulong)new FileInfo(tempSavePath).Length;
                if (existingLength > totalSize)
                {
                    SafeDeleteFile(tempSavePath);
                }
                else
                {
                    downloaded = existingLength;
                    downloadedBytesProgress?.Report(downloaded);
                    if (downloaded == totalSize)
                        return;
                }
            }

            try
            {
                while (downloaded < totalSize)
                {
                    ct.ThrowIfCancellationRequested();
                    ulong firstByte = downloaded;
                    ulong remaining = totalSize - downloaded;
                    ulong chunkLen = Math.Min((ulong)chunkSizeBytes, remaining);
                    ulong lastByte = firstByte + chunkLen - 1;

                    byte[] chunkData = await DownloadRangeChunkWithRetryAsync(url, firstByte, lastByte, totalSize, ct);
                    ct.ThrowIfCancellationRequested();

                    using (var fs = new FileStream(tempSavePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                    {
                        fs.Seek((long)firstByte, SeekOrigin.Begin);
                        fs.Write(chunkData, 0, chunkData.Length);
                        fs.Flush();
                    }

                    downloaded = firstByte + (ulong)chunkData.Length;
                    downloadedBytesProgress?.Report(downloaded);
                }
            }
            catch (RangeNotSupportedFallbackException)
            {
                // 远端不支持 Range：删除残留断点并立即切换至方案 A 流式整包下载
                SafeDeleteFile(tempSavePath);
                await DownloadFullFileStreamingWithRetryAsync(url, totalSize, tempSavePath, downloadedBytesProgress, ct);
            }
        }

        private async UniTask<byte[]> DownloadRangeChunkWithRetryAsync(
            string url,
            ulong firstByte,
            ulong lastByte,
            ulong totalSize,
            CancellationToken ct)
        {
            Exception lastError = null;
            ulong expectedChunkLen = lastByte - firstByte + 1;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using (UnityWebRequest request = CreateRangeRequest(url, firstByte, lastByte))
                    {
                        BoundedRangeDownloadHandler boundedHandler = null;
                        if (request.downloadHandler == null || request.downloadHandler is DownloadHandlerBuffer)
                        {
                            request.downloadHandler?.Dispose();
                            boundedHandler = new BoundedRangeDownloadHandler(expectedChunkLen);
                            request.downloadHandler = boundedHandler;
                        }

                        UnityWebRequestAsyncOperation op = request.SendWebRequest();
                        while (!op.isDone)
                        {
                            if (ct.IsCancellationRequested)
                            {
                                request.Abort();
                                ct.ThrowIfCancellationRequested();
                            }

                            long inFlightStatus = request.responseCode;
                            if ((boundedHandler != null && boundedHandler.ExceededLimit) ||
                                (inFlightStatus == 200 && totalSize > expectedChunkLen))
                            {
                                if (inFlightStatus == 200 || (boundedHandler != null && boundedHandler.ExceededLimit && totalSize > expectedChunkLen))
                                {
                                    rangeSupportState = -1;
                                    request.Abort();
                                    throw new RangeNotSupportedFallbackException();
                                }
                            }

                            await UniTask.Yield(PlayerLoopTiming.Update);
                        }

                        long statusCode = request.responseCode;
                        if (boundedHandler != null && boundedHandler.ExceededLimit)
                        {
                            if (statusCode == 200 || (statusCode == 0 && totalSize > expectedChunkLen))
                            {
                                rangeSupportState = -1;
                                throw new RangeNotSupportedFallbackException();
                            }
                            throw new IOException($"HTTP Range 响应长度超出分块上限（期望 {expectedChunkLen}）: {url}");
                        }

                        if (request.result != UnityWebRequest.Result.Success)
                            throw new IOException($"HTTP Range 请求失败 ({statusCode}): {url} - {request.error}");

                        byte[] data = request.downloadHandler.data ?? Array.Empty<byte>();

                        if (statusCode == 206)
                        {
                            rangeSupportState = 1;
                            if ((ulong)data.Length != expectedChunkLen)
                                throw new IOException($"HTTP 206 返回长度不匹配: 期望 {expectedChunkLen}，实际 {data.Length}");
                            return data;
                        }

                        if (statusCode == 200)
                        {
                            // 服务端忽略 Range 返回了 HTTP 200，自动标记降级为方案 A
                            rangeSupportState = -1;
                            if (firstByte == 0 && (ulong)data.Length == totalSize)
                                return data;

                            throw new RangeNotSupportedFallbackException();
                        }

                        throw new IOException($"非预期的 HTTP 状态码 {statusCode}: {url}");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (RangeNotSupportedFallbackException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < maxRetries)
                    {
                        float delay = retryBaseDelaySeconds * (1 << Math.Min(attempt, 5));
                        await UniTask.Delay(TimeSpan.FromSeconds(delay), ignoreTimeScale: true, cancellationToken: ct);
                    }
                }
            }

            throw new IOException($"分块下载失败（bytes={firstByte}-{lastByte}）: {url}", lastError);
        }

        /// <summary>
        /// 方案 A：不支持 HTTP Range 时的降级流式整包下载。
        /// 使用 Unity DownloadHandlerFile 直接流式写盘（内存占用恒定极低，避免大包 OOM）；
        /// 暂停或取消时立即 Abort 并删除未完成的临时文件，恢复后该包从 0 字节重下。
        /// </summary>
        private async UniTask DownloadFullFileStreamingWithRetryAsync(
            string url,
            ulong totalSize,
            string tempSavePath,
            IProgress<ulong> downloadedBytesProgress,
            CancellationToken ct)
        {
            if (totalSize == 0)
            {
                File.WriteAllBytes(tempSavePath, Array.Empty<byte>());
                downloadedBytesProgress?.Report(0);
                return;
            }

            Exception lastError = null;
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                SafeDeleteFile(tempSavePath);
                try
                {
                    using (UnityWebRequest request = CreateStreamingFileRequest(url, tempSavePath))
                    {
                        UnityWebRequestAsyncOperation op = request.SendWebRequest();
                        while (!op.isDone)
                        {
                            if (ct.IsCancellationRequested)
                            {
                                request.Abort();
                                SafeDeleteFile(tempSavePath);
                                ct.ThrowIfCancellationRequested();
                            }

                            downloadedBytesProgress?.Report(Math.Min(request.downloadedBytes, totalSize));
                            await UniTask.Yield(PlayerLoopTiming.Update);
                        }

                        if (ct.IsCancellationRequested)
                        {
                            SafeDeleteFile(tempSavePath);
                            ct.ThrowIfCancellationRequested();
                        }

                        if (request.result != UnityWebRequest.Result.Success)
                        {
                            SafeDeleteFile(tempSavePath);
                            throw new IOException($"HTTP 整包流式下载失败 ({request.responseCode}): {url} - {request.error}");
                        }

                        downloadedBytesProgress?.Report(totalSize);
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    SafeDeleteFile(tempSavePath);
                    throw;
                }
                catch (Exception ex)
                {
                    SafeDeleteFile(tempSavePath);
                    lastError = ex;
                    if (attempt < maxRetries)
                    {
                        float delay = retryBaseDelaySeconds * (1 << Math.Min(attempt, 5));
                        await UniTask.Delay(TimeSpan.FromSeconds(delay), ignoreTimeScale: true, cancellationToken: ct);
                    }
                }
            }

            throw new IOException($"整包流式下载失败（已重试 {maxRetries} 次）: {url}", lastError);
        }

        private static void SafeDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
