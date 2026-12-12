using System;
using System.Globalization;

namespace HFS.Bootstrapper.Web
{
    /// <summary>
    /// HTTP 条件请求（ETag / Last-Modified）。
    /// <para>
    /// MVC 的 FileStreamResult 不会自己判断 If-None-Match，重复下载只能全量重传；
    /// 这里手写判断：命中 304 时不占下载并发名额，也不包限速流。
    /// </para>
    /// </summary>
    public static class ConditionalRequest
    {
        /// <summary>用"大小 + 修改时间"生成强 ETag：文件一改就必然变，无需读内容算哈希。</summary>
        public static string BuildETag(long size, DateTimeOffset lastModified) =>
            $"\"{size:x}-{lastModified.UtcTicks:x}\"";

        /// <summary>ETag 优先于 If-Modified-Since（RFC 9110）；ETag 比较忽略弱前缀 W/。</summary>
        public static bool IsNotModified(string? ifNoneMatch, string? ifModifiedSince,
            string etag, DateTimeOffset lastModified)
        {
            if (!string.IsNullOrEmpty(ifNoneMatch))
            {
                if (ifNoneMatch.Trim() == "*") return true;
                foreach (var candidate in ifNoneMatch.Split(','))
                {
                    var value = candidate.Trim();
                    if (value.StartsWith("W/", StringComparison.OrdinalIgnoreCase)) value = value[2..];
                    if (string.Equals(value, etag, StringComparison.Ordinal)) return true;
                }
                return false;
            }

            if (string.IsNullOrEmpty(ifModifiedSince)) return false;
            if (!DateTimeOffset.TryParse(ifModifiedSince, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var since))
                return false;

            // HTTP 日期精度只到秒：比较前截断文件时间，否则"同一秒内保存"会被永远判成已修改
            var modified = new DateTimeOffset(
                lastModified.UtcTicks - lastModified.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            return modified <= since;
        }
    }
}
