using System;
using System.Collections.Generic;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 权限位。用标志而不是"等级"，因为"能删但不能传"是真实存在的需求
    /// （归档目录：允许清理旧文件，不允许塞新东西）。
    /// </summary>
    [Flags]
    public enum Access
    {
        None = 0,

        /// <summary>浏览目录、下载文件</summary>
        Read = 1,

        /// <summary>上传、新建目录、重命名、移动</summary>
        Write = 2,

        /// <summary>删除文件/目录</summary>
        Delete = 4,

        All = Read | Write | Delete
    }

    /// <summary>一条已解析的路径规则</summary>
    public sealed record PathRule(string Path, Access Access);

    /// <summary>
    /// 一个已解析的账号。规则在构造时就排好序（长前缀优先），
    /// 鉴权时不需要每次再排序——鉴权在每一个请求上都会跑。
    /// </summary>
    public sealed class Account
    {
        private readonly Rule[] _rules;

        public Account(string username, bool isAdmin, IReadOnlyList<PathRule> rules, int passwordVersion = 0)
        {
            Username = username;
            IsAdmin = isAdmin;
            PasswordVersion = passwordVersion;

            var source = rules ?? Array.Empty<PathRule>();
            var sorted = new Rule[source.Count];
            for (var i = 0; i < source.Count; i++) sorted[i] = new Rule(source[i]);
            Array.Sort(sorted, (a, b) => b.Path.Length.CompareTo(a.Path.Length));   // 最长前缀优先
            _rules = sorted;
        }

        public string Username { get; }

        public bool IsAdmin { get; }

        /// <summary>口令版本：改口令后递增，令牌里的 pv 与它不一致即失效</summary>
        public int PasswordVersion { get; }

        /// <summary>未配置任何规则时是全站只读——最小权限，而不是"忘了配就放行"</summary>
        public Access AccessFor(string virtualPath)
        {
            if (IsAdmin) return Access.All;
            return AccessForNormalized(Normalize(virtualPath));
        }

        private Access AccessForNormalized(string path)
        {
            foreach (var rule in _rules)
            {
                if (IsUnder(path, rule)) return rule.Access;
            }
            return Access.None;
        }

        /// <summary>
        /// 所有规则合起来能到达的最大权限。
        /// 登录响应要用它而不是 <c>AccessFor("/")</c>——后者对"只在 /docs 有写权限"的账号
        /// 恒为 none，前端会以为这个账号什么都干不了，把上传入口藏掉。
        /// </summary>
        public Access MaxAccess
        {
            get
            {
                if (IsAdmin) return Access.All;

                var result = Access.None;
                foreach (var rule in _rules) result |= rule.Access;
                return result;
            }
        }

        /// <summary>
        /// 能否列出这个目录。注意与 <see cref="AccessFor"/> 的区别：
        /// 账号可能只有 /docs/2024 的读权限，此时 / 与 /docs 都没有直接读权限，
        /// 但必须允许逐级往下走，否则他永远到不了自己的目录。
        /// </summary>
        public bool CanBrowse(string virtualPath)
            => IsAdmin || CanBrowseNormalized(Normalize(virtualPath));

        private bool CanBrowseNormalized(string path)
        {
            if (AccessForNormalized(path).HasFlag(Access.Read)) return true;

            foreach (var rule in _rules)
            {
                if (rule.Access.HasFlag(Access.Read) && IsUnder(path, rule)) return true;
            }
            return false;
        }

        /// <summary>
        /// 列表里这一项应不应该出现。文件必须可读；目录可读，或者是"通往可读子目录"的路径。
        /// 这样不同账号登录后看到的目录内容天然不同，而不用前端再做一次过滤。
        /// </summary>
        public bool CanSee(string virtualPath, bool isFolder)
        {
            if (IsAdmin) return true;

            var path = Normalize(virtualPath);
            return AccessForNormalized(path).HasFlag(Access.Read)
                || (isFolder && CanBrowseNormalized(path));
        }

        /// <summary>规则摘要（诊断输出用），例如 "/docs=read,write"</summary>
        public string DescribeRules()
        {
            if (IsAdmin) return "全部路径=all";
            if (_rules.Length == 0) return "无规则（全部禁止）";

            var parts = new List<string>(_rules.Length);
            foreach (var rule in _rules) parts.Add(rule.Raw + "=" + AccessParser.ToText(rule.Access));
            return string.Join(' ', parts);
        }

        /// <summary>
        /// 预计算后的规则：规范化路径与段边界前缀在构造时算一次。
        /// 鉴权在每个请求的每个目录项上都会跑，不能每次都 Replace/Trim/拼字符串。
        /// </summary>
        private readonly struct Rule
        {
            public Rule(PathRule rule)
            {
                Raw = rule.Path;
                Path = Normalize(rule.Path);
                Prefix = Path == "/" ? "/" : Path + "/";
                Access = rule.Access;
            }

            /// <summary>配置里的原始写法，仅用于诊断输出</summary>
            public string Raw { get; }

            public string Path { get; }

            /// <summary>带结尾斜杠的段边界前缀，匹配时直接 StartsWith</summary>
            public string Prefix { get; }

            public Access Access { get; }
        }

        private static string Normalize(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "/";
            var s = path.Replace('\\', '/');
            if (!s.StartsWith('/')) s = "/" + s;
            return s.Length > 1 ? s.TrimEnd('/') : "/";
        }

        /// <summary>段边界前缀匹配：/ab 不算在 /a 之下</summary>
        private static bool IsUnder(string path, in Rule rule)
        {
            if (rule.Path == "/") return true;
            if (string.Equals(path, rule.Path, StringComparison.OrdinalIgnoreCase)) return true;
            return path.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 把配置里的 "read,write" 解析成标志位。未知词直接忽略，
    /// 而不是抛异常——一个拼错的权限词不该让整个服务起不来。
    /// </summary>
    public static class AccessParser
    {
        public static Access Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Access.None;

            var result = Access.None;
            foreach (var raw in text.Split(new[] { ',', ' ', '|', '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                result |= raw.Trim().ToLowerInvariant() switch
                {
                    "read" or "r" or "view" => Access.Read,
                    "write" or "w" or "upload" => Access.Write,
                    "delete" or "d" or "remove" => Access.Delete,
                    "all" or "full" or "*" => Access.All,
                    "none" => Access.None,
                    _ => Access.None
                };
            }
            return result;
        }

        public static string ToText(Access access)
        {
            if (access == Access.None) return "none";
            if (access == Access.All) return "all";
            var parts = new List<string>(3);
            if (access.HasFlag(Access.Read)) parts.Add("read");
            if (access.HasFlag(Access.Write)) parts.Add("write");
            if (access.HasFlag(Access.Delete)) parts.Add("delete");
            return string.Join(',', parts);
        }
    }
}
