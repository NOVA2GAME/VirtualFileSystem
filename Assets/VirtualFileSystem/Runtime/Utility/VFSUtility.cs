using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 通用工具：确定性哈希、MD5 校验、路径规范化与格式化。
    /// </summary>
    public static class VFSUtility
    {
        private const int StreamBufferSize = 256 * 1024;

        /// <summary>
        /// 确定性 FNV-1a 32 位哈希（跨进程/跨平台结果恒定，禁止使用 string.GetHashCode）。
        /// </summary>
        public static uint ComputeFnv1a32(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0u;

            unchecked
            {
                const uint offsetBasis = 2166136261u;
                const uint prime = 16777619u;
                uint hash = offsetBasis;
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                for (int i = 0; i < bytes.Length; i++)
                {
                    hash ^= bytes[i];
                    hash *= prime;
                }
                return hash;
            }
        }

        public static string ComputeMd5Hex(byte[] data)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            using (var md5 = MD5.Create())
            {
                byte[] hashBytes = md5.ComputeHash(data);
                return BytesToHexLower(hashBytes);
            }
        }

        public static string ComputeMd5Hex(string utf8Text)
        {
            return ComputeMd5Hex(Encoding.UTF8.GetBytes(utf8Text ?? string.Empty));
        }

        public static string ComputeFileMd5Hex(string filePath)
        {
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize))
            using (var md5 = MD5.Create())
            {
                byte[] hashBytes = md5.ComputeHash(stream);
                return BytesToHexLower(hashBytes);
            }
        }

        public static async UniTask<string> ComputeFileMd5HexAsync(string filePath, CancellationToken ct = default)
        {
            return await UniTask.RunOnThreadPool(() =>
            {
                ct.ThrowIfCancellationRequested();
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize))
                using (var md5 = MD5.Create())
                {
                    byte[] buffer = new byte[StreamBufferSize];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        md5.TransformBlock(buffer, 0, read, null, 0);
                    }
                    md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    return BytesToHexLower(md5.Hash);
                }
            }, cancellationToken: ct);
        }

        public static bool IsValidMd5Hex(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 32)
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                if (!Uri.IsHexDigit(value[i]))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// 规范化 VFS 逻辑路径：统一正斜杠、去除首尾斜杠、合并连续斜杠。
        /// </summary>
        public static string NormalizeVfsPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string normalized = path.Trim().Replace('\\', '/');
            while (normalized.Contains("//"))
                normalized = normalized.Replace("//", "/");

            return normalized.Trim('/');
        }

        public static string NormalizeUnityPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            return path.Trim().Replace('\\', '/');
        }

        public static string FormatBytes(ulong bytes)
        {
            const double kb = 1024d;
            const double mb = kb * 1024d;
            const double gb = mb * 1024d;

            if (bytes >= gb) return $"{bytes / gb:F2} GB";
            if (bytes >= mb) return $"{bytes / mb:F2} MB";
            if (bytes >= kb) return $"{bytes / kb:F1} KB";
            return $"{bytes} B";
        }

        private static string BytesToHexLower(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append(bytes[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
