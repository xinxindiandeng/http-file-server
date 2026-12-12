using System;
using System.Collections.Generic;
using System.Linq;
using HFS.Bootstrapper.Security;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>账号与口令的写入。与“服务器设置”分开，各自只有一块职责。</summary>
    internal sealed class AccountSettingsService
    {
        private readonly HfsOptions _options;
        private readonly AccountStore _accounts;
        private readonly SettingsStore _store;
        private readonly AuditLog _audit;

        public AccountSettingsService(
            HfsOptions options, AccountStore accounts, SettingsStore store, AuditLog audit)
        {
            _options = options;
            _accounts = accounts;
            _store = store;
            _audit = audit;
        }

        public SettingsResult UpdateUsers(UpdateUsersRequest request, string actor, string? ip)
        {
            if (request?.Users == null) return SettingsResult.Fail("请求体为空");

            var existing = _options.Users ?? new List<AccountOptions>();
            var adminName = string.IsNullOrWhiteSpace(_options.AdminUser?.Username)
                ? "admin"
                : _options.AdminUser!.Username.Trim();

            var next = new List<AccountOptions>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in request.Users)
            {
                var name = entry.Username?.Trim();
                if (string.IsNullOrEmpty(name)) return SettingsResult.Fail("账号名不能为空");

                if (!SettingsValidator.IsValidUsername(name))
                    return SettingsResult.Fail($"账号名 “{name}” 不合法（不能含 / \\ : 或空白，长度 1–64）");

                if (string.Equals(name, adminName, StringComparison.OrdinalIgnoreCase))
                    return SettingsResult.Fail("管理员账号请用“修改口令”，不要在这里编辑");

                if (!seen.Add(name)) return SettingsResult.Fail($"账号 “{name}” 重复");

                var rules = new List<PathRuleOptions>();
                foreach (var rule in entry.Permissions ?? new List<RuleDto>())
                {
                    var normalized = SettingsValidator.NormalizeVirtualPath(rule.Path);
                    if (normalized == null)
                        return SettingsResult.Fail($"路径 “{rule.Path}” 不合法（必须以 / 开头且不含 ..）");

                    var access = rule.Access?.Trim();
                    if (!SettingsValidator.IsValidAccessText(access))
                        return SettingsResult.Fail($"权限 “{rule.Access}” 不合法（read/write/delete/none）");

                    rules.Add(new PathRuleOptions { Path = normalized, Access = access!.ToLowerInvariant() });
                }

                // 沿用原口令：前端拿不到哈希，也就不可能回传它；不回传就继承
                var previous = existing.FirstOrDefault(u => string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase));

                var account = new AccountOptions
                {
                    Username = name,
                    Permissions = rules,
                    PasswordHash = previous?.PasswordHash,
                    Password = previous?.Password,
                    PasswordVersion = previous?.PasswordVersion ?? 0
                };

                if (!string.IsNullOrEmpty(entry.Password))
                {
                    account.PasswordHash = PasswordHasher.Hash(entry.Password);
                    account.Password = null;
                    account.PasswordVersion = (previous?.PasswordVersion ?? 0) + 1;
                }

                next.Add(account);
            }

            _options.Users = next;
            _accounts.Reload();

            var saved = false;
            if (_options.SaveUserSettings)
            {
                _store.Save(includeData: false, includeUsers: true);
                saved = true;
            }

            _audit.Write("users.change", actor, ip,
                detail: string.Join(",", next.Select(u => u.Username)) + (saved ? " | saved" : " | not-saved"));

            return new SettingsResult { Ok = true, Saved = saved };
        }

        public SettingsResult ChangePassword(string username, ChangePasswordRequest request)
        {
            if (request == null) return SettingsResult.Fail("请求体为空");
            if (string.IsNullOrWhiteSpace(username)) return SettingsResult.Fail("未登录");

            if (string.IsNullOrEmpty(request.CurrentPassword))
                return SettingsResult.Fail("请输入当前口令");

            var newPassword = request.NewPassword ?? string.Empty;
            if (newPassword.Length < SettingsService.MinPasswordLength)
                return SettingsResult.Fail($"新口令至少 {SettingsService.MinPasswordLength} 位");

            if (newPassword == request.CurrentPassword)
                return SettingsResult.Fail("新口令不能与当前口令相同");

            if (_accounts.Verify(username, request.CurrentPassword) == null)
                return SettingsResult.Fail("当前口令不正确");

            var account = _accounts.Find(username);
            if (account == null) return SettingsResult.Fail("账号不存在");

            var hash = PasswordHasher.Hash(newPassword);

            if (account.IsAdmin)
            {
                var admin = _options.AdminUser ??= new AccountOptions();
                admin.PasswordHash = hash;
                admin.Password = null;
                admin.PasswordVersion = account.PasswordVersion + 1;
            }
            else
            {
                var user = (_options.Users ?? new List<AccountOptions>())
                    .FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

                if (user == null) return SettingsResult.Fail("账号不存在");

                user.PasswordHash = hash;
                user.Password = null;
                user.PasswordVersion = account.PasswordVersion + 1;
            }

            _accounts.Reload();

            var saved = false;
            if (_options.SaveUserSettings)
            {
                _store.Save(includeData: false, includeUsers: true);
                saved = true;
            }

            // 口令版本已变：之前签发的所有令牌（包括当前这个）都会在下次请求时被拒。
            // 这是刻意的——“改完口令旧会话还能用”等于没改。
            _audit.Write("password.change", username, null, result: "ok", detail: saved ? "saved" : "not-saved");

            return new SettingsResult { Ok = true, Saved = saved };
        }
    }
}
