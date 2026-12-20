using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 安全版本号标识符（同时适用于业务自定义的应用版本 AppVersion 与资源版本 ResVersion）：
    /// 不强制 x.y.z 格式，允许 [A-Za-z0-9._-]（长度 1~64），仅禁止路径穿越与非法文件名字符。
    /// </summary>
    public readonly struct VFSVersion : IEquatable<VFSVersion>, IComparable<VFSVersion>
    {
        private static readonly Regex SafeVersionPattern = new Regex(
            @"^[A-Za-z0-9][A-Za-z0-9._\-]{0,63}$",
            RegexOptions.Compiled);

        public string Value { get; }
        public bool IsValid => !string.IsNullOrEmpty(Value);

        private VFSVersion(string value)
        {
            Value = value;
        }

        public static bool TryParse(string text, out VFSVersion version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string trimmed = text.Trim();
            if (trimmed.EndsWith(".", StringComparison.Ordinal) ||
                trimmed.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                !SafeVersionPattern.IsMatch(trimmed))
            {
                return false;
            }

            version = new VFSVersion(trimmed);
            return true;
        }

        public static VFSVersion Parse(string text)
        {
            if (!TryParse(text, out VFSVersion version))
                throw new FormatException($"非法版本号格式: '{text}'（仅允许字母、数字、点、下划线与连字符，禁止路径字符与 '..'）。");
            return version;
        }

        /// <summary>
        /// 原样规范化应用版本号（保留业务自定义的完整格式，如 "1.0.0"、"1.0"、"v2_beta"；仅在为空或含非法路径字符时兜底清洗）。
        /// </summary>
        public static string NormalizeAppVersion(string applicationVersion)
        {
            if (TryParse(applicationVersion, out VFSVersion parsed))
                return parsed.Value;

            if (string.IsNullOrWhiteSpace(applicationVersion))
                return "1.0.0";

            var sb = new StringBuilder(applicationVersion.Length);
            string trimmed = applicationVersion.Trim();
            for (int i = 0; i < trimmed.Length && sb.Length < 64; i++)
            {
                char ch = trimmed[i];
                bool ok = (ch >= '0' && ch <= '9') ||
                          (ch >= 'A' && ch <= 'Z') ||
                          (ch >= 'a' && ch <= 'z') ||
                          ch == '.' || ch == '_' || ch == '-';
                sb.Append(ok ? ch : '_');
            }

            string cleaned = sb.ToString().Trim('.');
            while (cleaned.IndexOf("..", StringComparison.Ordinal) >= 0)
                cleaned = cleaned.Replace("..", "_");

            return TryParse(cleaned, out VFSVersion fallback) ? fallback.Value : "1.0.0";
        }

        public override string ToString() => IsValid ? Value : "0.0.0";

        public int CompareTo(VFSVersion other) =>
            string.Compare(Value ?? string.Empty, other.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public bool Equals(VFSVersion other) =>
            IsValid == other.IsValid &&
            string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object obj) => obj is VFSVersion other && Equals(other);

        public override int GetHashCode() =>
            StringComparer.OrdinalIgnoreCase.GetHashCode(Value ?? string.Empty);

        public static bool operator ==(VFSVersion left, VFSVersion right) => left.Equals(right);
        public static bool operator !=(VFSVersion left, VFSVersion right) => !left.Equals(right);
    }
}
