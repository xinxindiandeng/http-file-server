using System;
using System.Collections.Generic;
using System.IO;

namespace HFS.Core
{
    /// <summary>
    /// 虚拟主机规则：每行 <c>域名=根目录</c>，按请求 Host 选择不同的共享根。
    /// <para>
    /// 校验和运行期解析共用同一套规则，避免“存进去的格式”和“跑起来的格式”不一致。
    /// 只做精确匹配（不展开通配符）：多主机就多写几行，行为可预测、排障简单。
    /// </para>
    /// </summary>
    public static class VirtualHostRule
    {
        /// <summary>按请求 Host 找根目录；找不到或配置为空返回 null（继续用默认根）。</summary>
        public static string? Resolve(IEnumerable<string>? entries, string? requestHost)
        {
            var host = NormalizeHost(requestHost);
            if (host.Length == 0 || entries is null) return null;

            foreach (var entry in entries)
            {
                if (!TrySplit(entry, out var name, out var root)) continue;
                if (string.Equals(name, host, StringComparison.OrdinalIgnoreCase)) return root;
            }

            return null;
        }

        /// <summary>校验每一行；返回问题列表（空表示全部合法）。</summary>
        public static List<string> Validate(IEnumerable<string>? entries)
        {
            var problems = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries ?? Array.Empty<string>())
            {
                var text = (entry ?? string.Empty).Trim();
                if (text.Length == 0) continue;

                if (!TrySplit(text, out var host, out var root))
                {
                    problems.Add($"虚拟主机条目缺少 '='：{text}");
                    continue;
                }

                if (host.Length == 0 || host.IndexOf(':') >= 0 || host.IndexOf('/') >= 0)
                    problems.Add($"虚拟主机域名不合法：{text}");
                else if (!seen.Add(host))
                    problems.Add($"虚拟主机域名重复：{host}");

                if (!Path.IsPathRooted(root))
                    problems.Add($"虚拟主机根目录必须是绝对路径：{text}");
            }

            return problems;
        }

        /// <summary>去掉空白行、统一成 <c>域名=根目录</c>，并去重（保留先出现的）。</summary>
        public static List<string> Normalize(IEnumerable<string>? entries)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries ?? Array.Empty<string>())
            {
                if (!TrySplit(entry, out var host, out var root)) continue;
                if (!seen.Add(host)) continue;
                result.Add(host + "=" + root);
            }

            return result;
        }

        private static bool TrySplit(string? entry, out string host, out string root)
        {
            host = string.Empty;
            root = string.Empty;

            var text = (entry ?? string.Empty).Trim();
            if (text.Length == 0) return false;

            var index = text.IndexOf('=');
            if (index <= 0 || index == text.Length - 1) return false;

            host = text[..index].Trim();
            root = text[(index + 1)..].Trim();
            return host.Length > 0 && root.Length > 0;
        }

        private static string NormalizeHost(string? raw)
        {
            var host = (raw ?? string.Empty).Trim().TrimEnd('.');
            // Request.Host.Host 已去端口；这里防御性处理 "example.com:8080"
            var colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon) host = host[..colon];
            return host;
        }
    }
}
