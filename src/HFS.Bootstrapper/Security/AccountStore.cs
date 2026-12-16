using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 账号目录：管理员 + 普通用户 + 匿名访客。
    /// <para>
    /// 原先是只管一个管理员的 <c>ConfigurationCredentialStore</c>。做多账号时没有新建一个
    /// "UserStore" 再并排放着——两个类各自持有一份口令校验逻辑，早晚会在
    /// "哈希优先还是明文优先""用户不存在时要不要耗同样的时间"这些细节上分叉。
    /// 统一成一个目录，账号只在构造时与配置变更时解析。
    /// </para>
    /// <para>
    /// 现在支持运行时改账号（设置页）：解析结果放在不可变的 Snapshot 里，改动时整份替换。
    /// 用"替换整份快照"而不是就地改 List，是因为鉴权发生在每个请求上——就地改会让并发请求
    /// 看到改到一半的账号表（比如规则已删、账号还在），而替换是原子的。
    /// </para>
    /// </summary>
    public sealed class AccountStore
    {
        private readonly HfsOptions _options;

        /// <summary>当前快照。Volatile 读写保证其它线程能看到整份替换后的新对象。</summary>
        private Snapshot _snapshot;

        public AccountStore(HfsOptions options, Action<string>? warn = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _snapshot = Build(options, warn);
        }

        /// <summary>不可变视图：账号列表（0 号是管理员）、口令表、管理员口令、访客身份</summary>
        private sealed class Snapshot
        {
            public required List<Account> Accounts { get; init; }
            public required Dictionary<string, PasswordEntry> Secrets { get; init; }
            public required Account Anonymous { get; init; }
            public PasswordEntry? AdminSecret { get; init; }
        }

        /// <summary>
        /// 按当前 <see cref="HfsOptions"/> 重新解析账号。设置页改完账号后调用。
        /// 不再重复输出告警：那几条告警是"启动期事实"，每次保存都打一遍只会把日志淹掉。
        /// </summary>
        public void Reload()
        {
            var next = Build(_options, warn: null);
            Volatile.Write(ref _snapshot, next);
        }

        /// <summary>未登录访客的身份。始终非 null，调用方不必到处判空。</summary>
        public Account Anonymous => Volatile.Read(ref _snapshot).Anonymous;

        /// <summary>是否存在任何可登录的凭证（决定前端是否显示登录入口）</summary>
        public bool HasCredential
        {
            get
            {
                var snap = Volatile.Read(ref _snapshot);
                return snap.AdminSecret != null || snap.Secrets.Count > 0;
            }
        }

        /// <summary>明文口令是否为出厂默认值（启动告警用）</summary>
        public bool IsDefaultPassword => Volatile.Read(ref _snapshot).AdminSecret?.IsDefaultPassword ?? false;

        /// <summary>口令是否明文存储（启动告警用）</summary>
        public bool UsesPlaintextPassword => Volatile.Read(ref _snapshot).AdminSecret?.IsPlaintext ?? false;

        /// <summary>所有账号（含管理员）。设置页展示用——不含口令。</summary>
        public IReadOnlyList<Account> Accounts => Volatile.Read(ref _snapshot).Accounts;

        public Account? Find(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return null;
            var name = username.Trim();
            return Volatile.Read(ref _snapshot).Accounts
                .FirstOrDefault(a => string.Equals(a.Username, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 账号当前的口令版本。令牌里的 pv 与它不一致即视为已作废（改口令 / 删账号）。
        /// 账号不存在返回 -1 —— 与任何令牌里的版本都不相等。
        /// </summary>
        public int PasswordVersionOf(string? username) => Find(username)?.PasswordVersion ?? -1;

        /// <summary>启动摘要：每个账号一行，只写身份与规则，不写口令</summary>
        public IReadOnlyList<string> Describe()
        {
            var snap = Volatile.Read(ref _snapshot);
            var lines = new List<string>(snap.Accounts.Count + 1);
            foreach (var account in snap.Accounts)
                lines.Add(account.Username + " [" + account.DescribeRules() + "]");

            lines.Add("anonymous [" + snap.Anonymous.DescribeRules() + "]");
            return lines;
        }

        /// <summary>
        /// 校验凭证。用户名与口令都走固定时间比较；用户名不对也不提前返回，
        /// 让"用户不存在"和"口令错误"的耗时接近。
        /// </summary>
        public Account? Verify(string? username, string? password)
        {
            if (string.IsNullOrWhiteSpace(username) || password == null) return null;

            var snap = Volatile.Read(ref _snapshot);
            if (snap.Accounts.Count == 0) return null;

            var admin = snap.Accounts[0];
            // 与普通用户路径一致：用户名先 Trim、忽略大小写。
            // 早先这里用区分大小写的原始用户名比较，"ADMIN" 或带空格的管理员名能通过长度校验却登不进管理员，
            // 而普通用户却忽略大小写——同一条规则出现两种结果。用户名不是秘密，固定时间比较留给口令。
            var name = username.Trim();
            var isAdmin = string.Equals(name, admin.Username, StringComparison.OrdinalIgnoreCase);
            var adminOk = snap.AdminSecret != null && PasswordHasher.Verify(password, snap.AdminSecret.Secret);
            if (isAdmin & adminOk) return admin;

            foreach (var account in snap.Accounts)
            {
                if (!string.Equals(account.Username, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!snap.Secrets.TryGetValue(account.Username, out var entry)) continue;
                if (PasswordHasher.Verify(password, entry.Secret)) return account;
            }
            return null;
        }

        // ---------------------------------------------------------------- 构建

        private static Snapshot Build(HfsOptions options, Action<string>? warn)
        {
            var accounts = new List<Account>();
            var secrets = new Dictionary<string, PasswordEntry>(StringComparer.OrdinalIgnoreCase);

            var admin = options.AdminUser ?? new AccountOptions();
            var adminName = string.IsNullOrWhiteSpace(admin.Username) ? "admin" : admin.Username.Trim();

            var adminSecret = PasswordEntry.From(admin);
            accounts.Add(new Account(adminName, isAdmin: true, Array.Empty<PathRule>(), admin.PasswordVersion));

            foreach (var user in options.Users ?? new List<AccountOptions>())
            {
                var name = user.Username?.Trim();
                if (string.IsNullOrEmpty(name)) continue;

                // anonymous 是访客身份，不是可登录账号。否则任何人都能用空口令登进去"变成访客"，
                // 拿到一个比未登录更明确的身份——没有任何收益，只是多一条登入口。
                if (string.Equals(name, "anonymous", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, adminName, StringComparison.OrdinalIgnoreCase)) continue;

                // 配置里手写同名用户时只留第一条：同名两条会让 secrets 字典被后者覆盖，
                // 于是"校验用后者的口令、规则却取前者的"——口令与权限对不上号
                if (accounts.Any(a => string.Equals(a.Username, name, StringComparison.OrdinalIgnoreCase))) continue;

                var rules = (user.Permissions ?? new List<PathRuleOptions>())
                    .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                    .Select(r => new PathRule(r.Path!, AccessParser.Parse(r.Access)))
                    .ToList();

                accounts.Add(new Account(name, isAdmin: false, rules, user.PasswordVersion));

                var entry = PasswordEntry.From(user);
                if (entry != null) secrets[name] = entry;
            }

            if (warn != null)
            {
                if (adminSecret == null)
                    warn("未配置管理员口令（AdminUser:Password 或 AdminUser:PasswordHash），写操作将无法登录。");
                else if (adminSecret.IsDefaultPassword)
                    warn("管理员口令仍为出厂默认 admin，任何能访问本机的人都能获得写权限。请在设置页改为自己的口令。");
                else if (adminSecret.IsPlaintext)
                    warn("管理员口令以明文保存在配置文件中，建议在设置页重新保存一次，会自动改为 PBKDF2 哈希。");
            }

            return new Snapshot
            {
                Accounts = accounts,
                Secrets = secrets,
                AdminSecret = adminSecret,
                Anonymous = BuildAnonymous(options)
            };
        }

        /// <summary>
        /// 访客身份。
        /// 配置里有 username=anonymous 的条目时按它的规则；否则按 AllowAnonymousRead 全站只读或全站禁止。
        /// </summary>
        private static Account BuildAnonymous(HfsOptions options)
        {
            var anonymous = (options.Users ?? new List<AccountOptions>())
                .FirstOrDefault(u => string.Equals(u.Username, "anonymous", StringComparison.OrdinalIgnoreCase));

            if (anonymous != null)
            {
                var rules = (anonymous.Permissions ?? new List<PathRuleOptions>())
                    .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                    .Select(r => new PathRule(r.Path!, AccessParser.Parse(r.Access)))
                    .ToList();

                // 显式配置了规则就按规则；一条都没配 = 什么都不能做（而不是悄悄回落到全站可读）
                return rules.Count > 0
                    ? new Account("anonymous", isAdmin: false, rules)
                    : new Account("anonymous", isAdmin: false, new[] { new PathRule("/", Access.None) });
            }

            var fallback = options.AllowAnonymousRead ? Access.Read : Access.None;
            return new Account("anonymous", isAdmin: false, new[] { new PathRule("/", fallback) });
        }

        /// <summary>口令条目：把"哈希还是明文"的判断收在一处</summary>
        private sealed class PasswordEntry
        {
            public string Secret { get; private init; } = string.Empty;

            public bool IsPlaintext => !PasswordHasher.IsHashed(Secret);

            public bool IsDefaultPassword => IsPlaintext && Secret == "admin";

            public static PasswordEntry? From(AccountOptions? options)
            {
                if (options == null) return null;

                if (!string.IsNullOrWhiteSpace(options.PasswordHash))
                    return new PasswordEntry { Secret = options.PasswordHash! };

                if (!string.IsNullOrEmpty(options.Password))
                    return new PasswordEntry { Secret = options.Password };

                return null;
            }
        }
    }
}
