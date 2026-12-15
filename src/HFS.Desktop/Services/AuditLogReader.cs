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
    /// <summary>
    /// 读审计目录里最新的文件。
    /// 只留尾部 N 行——审计按天累积，一天几万条很常见；读的时候用固定大小的队列滚过去，
    /// 内存里始终只留 N 行，不会把整天的记录堆成 List。
    /// </summary>
    public sealed class AuditLogReader
    {
        public async Task<IReadOnlyList<AuditRow>> ReadRecentAsync(
            string? directory, Account? viewer, int lineCount = 300)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return Array.Empty<AuditRow>();

            var file = Directory.EnumerateFiles(directory, "audit-*.log")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (file == null) return Array.Empty<AuditRow>();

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
            return rows;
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

        /// <summary>
        /// 顺序读完整份文件，用定长队列只留最后 N 行。
        /// <para>
        /// ponytail: 代价是 O(文件大小)，每次刷新都从头扫一遍。审计文件一天几万行、几十 MB，
        /// 桌面端只在切页/手动刷新时读一次，实测没有卡顿；真遇到超大日志再改成从文件尾部
        /// seek 倒读（要把 UTF-8 多字节的截断处理掉），现阶段不值得。
        /// </para>
        /// </summary>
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
