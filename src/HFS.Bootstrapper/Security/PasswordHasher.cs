using System;
using System.Security.Cryptography;
using System.Text;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// PBKDF2-SHA256 口令哈希。
    /// <para>
    /// 存储格式：<c>pbkdf2-sha256$迭代次数$saltBase64$hashBase64</c>
    /// 迭代次数写进字符串，将来提高强度时旧哈希仍可校验（用旧迭代次数）。
    /// </para>
    /// </summary>
    public static class PasswordHasher
    {
        private const string Prefix = "pbkdf2-sha256";
        private const int DefaultIterations = 210_000;   // OWASP 2023 对 PBKDF2-SHA256 的建议下限
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private const int MaxIterations = 5_000_000;

        public static string Hash(string password, int iterations = DefaultIterations)
        {
            if (password == null) throw new ArgumentNullException(nameof(password));
            if (iterations < 10_000) iterations = 10_000;

            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var hash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashSize);

            return string.Join('$', Prefix, iterations.ToString(), Convert.ToBase64String(salt), Convert.ToBase64String(hash));
        }

        /// <summary>
        /// 校验口令。stored 不是 PBKDF2 格式时按"遗留明文"处理。
        /// 一个入口同时处理两种存储形态，调用方不必自己判断是哈希还是明文。
        /// </summary>
        public static bool Verify(string password, string stored)
        {
            if (password == null || string.IsNullOrEmpty(stored)) return false;

            if (IsHashed(stored))
            {
                var parts = stored.Split('$');
                if (parts.Length != 4) return false;

                // 迭代次数设上限：配置被篡改时（如 2^31 次）不能把一次登录变成无限期的 CPU 占用
                if (!int.TryParse(parts[1], out var iterations)
                    || iterations <= 0 || iterations > MaxIterations) return false;
                byte[] salt, expected;
                try
                {
                    salt = Convert.FromBase64String(parts[2]);
                    expected = Convert.FromBase64String(parts[3]);
                }
                catch (FormatException)
                {
                    return false;
                }

                // 盐与摘要长度必须与生成时一致。不能照搬 stored 里的长度去派生：
                // 若 expected 为空，Pbkdf2 会派生出 0 字节并与空数组"恒等"，等于任意口令都能通过
                if (salt.Length != SaltSize || expected.Length != HashSize) return false;

                var actual = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashSize);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }

            // 兼容历史明文配置（会在启动时告警并建议迁移为 PasswordHash）
            return FixedTimeEquals(password, stored);
        }

        /// <summary>判断一个存储值是否为 PBKDF2 哈希</summary>
        public static bool IsHashed(string? stored)
            => !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix + "$", StringComparison.Ordinal);

        /// <summary>固定时间字符串比较，长度不同也不提前返回</summary>
        public static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return a == b;
            var ba = Encoding.UTF8.GetBytes(a);
            var bb = Encoding.UTF8.GetBytes(b);
            return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
        }
    }
}
