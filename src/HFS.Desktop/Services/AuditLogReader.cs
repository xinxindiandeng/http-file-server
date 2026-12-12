using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Desktop.ViewModels;

namespace HFS.Desktop.Services
{
    /// <summary>一次审计读取的结果：行 + 文件名，页面只负责展示。</summary>
    public sealed record AuditTail(IReadOnlyList<AuditRow> Rows, string FileName);

    /// <summary>
    /// 读审计目录里最新的文件。
    /// 只取尾部 N 行——审计按天累积，一天几万条很常见，整份读进来再截断是白花内存。
    /// </summary>
    public sealed class AuditLogReader
    {
        public async Task<AuditTail> ReadRecentAsync(
            string? directory, Account? viewer, int lineCount = 300)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return new AuditTail(Array.Empty<AuditRow>(), string.Empty);

            var file = Directory.EnumerateFiles(directory, "audit-*.log")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (file == null) return new AuditTail(Array.Empty<AuditRow>(), string.Empty);

            var rows = new List<AuditRow>();
            foreach (var line in await ReadTailAsync(file, lineCount).ConfigureAwait(true))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var row = Parse(line);
                if (row != null) rows.Add(row);
            }

            // 身份预览时只显示这个人自己的操作，与"他看到什么"保持一致
            if (viewer != null && !viewer.IsAdmin)
            {
                rows = rows
                    .Where(r => string.Equals(r.User, viewer.Username, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            rows.Reverse();
            return new AuditTail(rows, Path.GetFileName(file));
        }

        private static AuditRow? Parse(string line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                string Get(string name) => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
                    ? node.GetString() ?? string.Empty
                    : string.Empty;

                var ts = Get("ts");
                var time = DateTimeOffset.TryParse(ts, out var parsed)
                    ? parsed.ToLocalTime().ToString("MM-dd HH:mm:ss")
                    : ts;

                return new AuditRow(time, Get("action"), Get("user"), Get("ip"), Get("path"),
                    Get("result"), Get("detail"));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>从文件尾部倒着读，凑够 N 行就停（不解析前面的内容）</summary>
        private static async Task<IReadOnlyList<string>> ReadTailAsync(string path, int count)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            var buffer = new Queue<string>(count);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                buffer.Enqueue(line);
                if (buffer.Count > count) buffer.Dequeue();
            }

            return buffer.ToArray();
        }
    }
}
