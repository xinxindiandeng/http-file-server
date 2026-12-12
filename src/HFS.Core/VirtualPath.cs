using System;
using System.Collections.Generic;

namespace HFS.Core
{
    /// <summary>虚拟路径规范化。放在一处，供目录列举、文件操作、搜索共用。</summary>
    internal static class VirtualPath
    {
        /// <summary>
        /// 统一分隔符、折叠重复斜杠、丢弃 "." 段。
        /// 任何 ".." 段直接拒绝（宁可误拒，也不做半吊子的路径收敛）。
        /// </summary>
        public static string? Normalize(string? virtualPath)
        {
            if (string.IsNullOrWhiteSpace(virtualPath)) return "/";

            var s = virtualPath.Trim().Replace('\\', '/');

            // 控制字符（含 NUL）在 Windows 上会被截断或被底层 API 解释，必须拒绝
            foreach (var ch in s)
            {
                if (ch < 0x20 || ch == 0x7F) return null;
            }

            if (!s.StartsWith('/')) s = "/" + s;

            // 快路径：控制器传来的路径绝大多数已经是规范形式。
            // 满足下面全部条件时，完整处理只会原样返回，直接省掉 Split + List + Join 三次分配。
            if (IsNormalized(s)) return s;

            var segments = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>(segments.Length);
            foreach (var seg in segments)
            {
                if (seg == ".") continue;
                if (seg == "..") return null;          // 显式拒绝父目录引用
                kept.Add(seg);
            }

            return kept.Count == 0 ? "/" : "/" + string.Join('/', kept);
        }

        /// <summary>
        /// 判断路径是否已经是 <see cref="Normalize"/> 的输出形式。
        /// 只要有一处需要折叠（重复斜杠、结尾斜杠、"." / ".." 段）就走慢路径。
        /// </summary>
        private static bool IsNormalized(string s)
        {
            if (s.Length > 1 && s[^1] == '/') return false;
            if (s.Contains("//", StringComparison.Ordinal)) return false;
            if (s.Contains("/./", StringComparison.Ordinal) || s.EndsWith("/.", StringComparison.Ordinal))
                return false;
            if (s.Contains("/../", StringComparison.Ordinal) || s.EndsWith("/..", StringComparison.Ordinal))
                return false;
            return true;
        }
    }
}
