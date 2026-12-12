using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// JWT 签名密钥解析器。
    /// <para>
    /// 原实现把密钥硬编码在 appsettings.json 里，并在代码里留了同一条默认值兜底。
    /// 结果：任何人拿到仓库就能用公开密钥签一个 role=Admin 的令牌，直接绕过登录。
    /// 这里改为"配置留空就随机生成并持久化到本机文件"，且把已知的示例密钥视为未配置。
    /// </para>
    /// </summary>
    public static class JwtKeyProvider
    {
        /// <summary>历史上出现在仓库里的示例密钥，一律视为"未配置"</summary>
        private static readonly string[] KnownWeakSecrets =
        {
            "YourSuperSecretKeyForJwtTokenGeneration2024!",
            "ThisIsASecretKeyForHFS_ThisIsASecretKeyForHFS",
            "changeme",
            "secret",
        };

        private const int MinKeyBytes = 32;   // HS256 建议 >= 256 bit

        public sealed class Resolved
        {
            public Resolved(byte[] key, string origin, bool isGenerated)
            {
                Key = key;
                Origin = origin;
                IsGenerated = isGenerated;
            }

            public byte[] Key { get; }
            public string Origin { get; }
            public bool IsGenerated { get; }
        }

        /// <param name="configured">配置中的密钥（可为 null）</param>
        /// <param name="keyFilePath">自动生成时的持久化路径</param>
        /// <param name="warnings">收集告警文本</param>
        public static Resolved Resolve(string? configured, string keyFilePath, Action<string> warnings)
        {
            // 环境变量优先，方便容器化部署不落盘
            var env = Environment.GetEnvironmentVariable("HFS_JWT_SECRET");
            if (!string.IsNullOrWhiteSpace(env)) configured = env;

            if (!string.IsNullOrWhiteSpace(configured))
            {
                var trimmed = configured.Trim();
                if (Array.Exists(KnownWeakSecrets, s => string.Equals(s, trimmed, StringComparison.Ordinal)))
                {
                    warnings("配置中的 JwtSecret 是公开示例值，已被忽略；将改用本机随机密钥。");
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes(trimmed);
                    if (bytes.Length < MinKeyBytes)
                    {
                        warnings($"配置中的 JwtSecret 长度不足 {MinKeyBytes} 字节，已用 SHA-256 派生为 256 位密钥。建议改为 32 字节以上的随机串。");
                        bytes = SHA256.HashData(bytes);
                    }
                    return new Resolved(bytes, "配置文件/环境变量", false);
                }
            }

            // 复用已持久化的随机密钥，保证重启后已签发的令牌仍有效
            if (File.Exists(keyFilePath))
            {
                try
                {
                    var b64 = File.ReadAllText(keyFilePath).Trim();
                    var bytes = Convert.FromBase64String(b64);
                    if (bytes.Length >= MinKeyBytes)
                        return new Resolved(bytes, keyFilePath, true);
                    warnings($"密钥文件 {keyFilePath} 内容无效，将重新生成。");
                }
                catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
                {
                    warnings($"读取密钥文件 {keyFilePath} 失败（{e.GetType().Name}），将重新生成。");
                }
            }

            var fresh = RandomNumberGenerator.GetBytes(MinKeyBytes);
            try
            {
                var dir = Path.GetDirectoryName(keyFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(keyFilePath, Convert.ToBase64String(fresh));
                TryRestrictPermissions(keyFilePath);
                return new Resolved(fresh, keyFilePath, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                warnings($"无法持久化 JWT 密钥（{e.GetType().Name}），本次使用内存密钥：进程重启后所有令牌失效。");
                return new Resolved(fresh, "内存（未持久化）", true);
            }
        }

        private static void TryRestrictPermissions(string path)
        {
            if (OperatingSystem.IsWindows()) return;   // Windows 走 ACL，此处忽略
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // 尽力而为
            }
        }
    }
}
