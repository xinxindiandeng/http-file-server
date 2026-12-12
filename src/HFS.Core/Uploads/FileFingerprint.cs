using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace HFS.Core.Uploads
{
    /// <summary>
    /// 文件指纹：秒传用的内容键。
    /// <para>
    /// 算法（Web 端 <c>api.js</c> 与服务端必须逐字节一致）：
    /// <c>size 的 8 字节小端 + 前 256KB + 后 256KB</c> 的 SHA-256，十六进制小写。
    /// 不读全文件，GB 级文件也只花 512KB IO——秒传本来就发生在"传之前"，
    /// 让客户端把 10GB 读一遍再算哈希，用户早就等不及了。
    /// </para>
    /// <para>
    /// ponytail: 只采样头尾，因此"大小相同、头尾相同、中间不同"的文件会得到相同指纹（误判秒传）。
    /// 这个概率在真实文件里极低；升级路径是流式全量 SHA-256 或分片哈希树。
    /// </para>
    /// </summary>
    public static class FileFingerprint
    {
        /// <summary>头/尾各取多少字节参与指纹</summary>
        public const int SampleBytes = 256 * 1024;

        /// <summary>十六进制指纹长度（SHA-256 = 32 字节）</summary>
        public const int HexLength = 64;

        /// <summary>是否是服务端可接受的指纹格式（64 位小写十六进制）</summary>
        public static bool IsValid(string? fingerprint)
        {
            if (fingerprint == null || fingerprint.Length != HexLength) return false;

            foreach (var c in fingerprint)
            {
                var ok = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
                if (!ok) return false;
            }

            return true;
        }

        /// <summary>计算指纹。流必须可定位（只用于文件流）。</summary>
        public static async Task<string> ComputeAsync(
            Stream stream, long length, CancellationToken cancellationToken)
        {
            if (!stream.CanSeek) throw new ArgumentException("指纹计算需要可定位的流", nameof(stream));
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            // BitConverter 在项目支持的所有平台上都是小端；Web 端用 DataView 明确写小端
            hash.AppendData(BitConverter.GetBytes(length));

            var headLength = Math.Min(length, SampleBytes);
            await AppendRangeAsync(hash, stream, 0, headLength, cancellationToken).ConfigureAwait(false);

            // 小文件头尾重叠时不重复读：从头之后才开始算尾
            var tailStart = Math.Max(headLength, length - SampleBytes);
            if (tailStart < length)
                await AppendRangeAsync(hash, stream, tailStart, length - tailStart, cancellationToken)
                    .ConfigureAwait(false);

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }

        private static async Task AppendRangeAsync(
            IncrementalHash hash, Stream stream, long start, long count, CancellationToken cancellationToken)
        {
            if (count <= 0) return;

            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                stream.Position = start;
                var remaining = count;

                while (remaining > 0)
                {
                    var want = (int)Math.Min(buffer.Length, remaining);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken)
                        .ConfigureAwait(false);
                    if (read <= 0) break;

                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
