using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Services;
using HFS.Core;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 设置快照：把配置 + 运行态 + 账号表拼成一份给前端读的只读视图。
    /// 只读、无副作用，方便和“写”的协作者分开演进。
    /// </summary>
    internal sealed class SettingsSnapshotReader
    {
        private readonly HfsOptions _options;
        private readonly AccountStore _accounts;
        private readonly SettingsStore _store;
        private readonly ServerRuntime _runtime;
        private readonly DdnsState? _ddns;

        public SettingsSnapshotReader(
            HfsOptions options, AccountStore accounts, SettingsStore store, ServerRuntime runtime,
            DdnsState? ddns = null)
        {
            _options = options;
            _accounts = accounts;
            _store = store;
            _runtime = runtime;
            _ddns = ddns;
        }

        public SettingsDto Build(string version)
        {
            var rules = new List<RuleDto>();
            var users = new List<UserDto>();

            foreach (var account in _accounts.Accounts)
            {
                var options = account.IsAdmin
                    ? _options.AdminUser
                    : (_options.Users ?? new List<AccountOptions>())
                        .FirstOrDefault(u => string.Equals(u.Username, account.Username, StringComparison.OrdinalIgnoreCase));

                users.Add(new UserDto
                {
                    Username = account.Username,
                    IsAdmin = account.IsAdmin,
                    IsAnonymous = false,
                    HasPassword = !string.IsNullOrEmpty(SecretOf(options)),
                    IsDefaultPassword = account.IsAdmin && _accounts.IsDefaultPassword,
                    PasswordVersion = account.PasswordVersion,
                    MaxAccess = AccessParser.ToText(account.MaxAccess),
                    Rules = ToRules(options?.Permissions)
                });
            }

            // 访客条目单独列出：它不可登录，但“匿名能干什么”是安全设置里最该被看见的一行
            var anonymous = (_options.Users ?? new List<AccountOptions>())
                .FirstOrDefault(u => string.Equals(u.Username, "anonymous", StringComparison.OrdinalIgnoreCase));

            users.Add(new UserDto
            {
                Username = "anonymous",
                IsAdmin = false,
                IsAnonymous = true,
                HasPassword = false,
                PasswordVersion = 0,
                MaxAccess = AccessParser.ToText(_accounts.Anonymous.MaxAccess),
                Rules = anonymous != null
                    ? ToRules(anonymous.Permissions)
                    : new List<RuleDto>
                    {
                        new() { Path = "/", Access = AccessParser.ToText(_accounts.Anonymous.MaxAccess) }
                    }
            });

            return new SettingsDto
            {
                Version = version,
                Runtime = new RuntimeDto
                {
                    Urls = _runtime.Urls.ToList(),
                    PublicUrls = (_runtime.PublicUrls.Length > 0 ? _runtime.PublicUrls : _runtime.Urls).ToList(),
                    BindSummary = _runtime.BindSummary,
                    HttpsActive = _runtime.HttpsActive,
                    RootPath = _runtime.RootPath,
                    BaseDirectory = _runtime.BaseDirectory,
                    SettingsFile = _store.Path,
                    AuditDirectory = _runtime.AuditDirectory,
                    // 存的是键名（重启后要靠它重新比对），显示出去必须是中文标签
                    PendingRestart = _runtime.PendingRestart.Select(SettingsRestartCatalog.LabelOf).ToList()
                },
                Certificate = new CertificateDto
                {
                    Subject = _runtime.CertificateSubject ?? string.Empty,
                    Issuer = _runtime.CertificateIssuer ?? string.Empty,
                    NotAfter = _runtime.CertificateNotAfter?.ToString("yyyy-MM-dd") ?? string.Empty,
                    Thumbprint = _runtime.CertificateThumbprint ?? string.Empty,
                    SelfSigned = _runtime.CertificateSelfSigned,
                    Path = _options.CertificatePath ?? _runtime.CertificatePath ?? string.Empty,
                    Present = !string.IsNullOrEmpty(_runtime.CertificateSubject)
                },
                Security = new SecurityDto
                {
                    AdminConfigured = _accounts.HasCredential,
                    DefaultPassword = _accounts.IsDefaultPassword,
                    PlaintextPassword = _accounts.UsesPlaintextPassword,
                    HttpsActive = _runtime.HttpsActive,
                    AuditEnabled = _options.AuditEnabled,
                    LockoutEnabled = _options.LoginLockoutEnabled,
                    LockoutThreshold = _options.LoginLockoutThreshold,
                    LockoutMinutes = _options.LoginLockoutMinutes,
                    RateLimitPerMinute = _options.RateLimitPerMinute,
                    AnonymousRead = _options.AllowAnonymousRead,
                    TrustedProxies = (_options.TrustedProxies ?? new List<string>()).ToList(),
                    Warnings = BuildWarnings()
                },
                Server = new ServerDto
                {
                    RootPath = _options.RootPath,
                    Port = _options.Port,
                    BindAddress = _options.BindAddress,
                    PublicHost = _options.PublicHost ?? string.Empty,
                    VirtualHosts = (_options.VirtualHosts ?? new List<string>()).ToList(),
                    HttpsMode = HttpsModeOf(_options),
                    HttpsPort = _options.HttpsPort,
                    UseHttpsRedirection = _options.UseHttpsRedirection,
                    CertificatePath = _options.CertificatePath ?? string.Empty,
                    HasCertificatePassword = !string.IsNullOrEmpty(_options.CertificatePassword),
                    VirtualFolders = (_options.VirtualFolders ?? new List<VirtualFolderOptions>())
                        .Where(v => !string.IsNullOrWhiteSpace(v.Name))
                        .Select(v => new VirtualFolderDto
                        {
                            Name = v.Name,
                            Path = v.Path,
                            Exists = Directory.Exists(SettingsPaths.ResolveMountPath(_runtime, _options, v.Path))
                        })
                        .ToList()
                },
                Transfer = new TransferDto
                {
                    MaxUploadBytes = _options.MaxUploadBytes,
                    MaxDownloadSpeed = _options.MaxDownloadSpeed,
                    MaxUploadSpeed = _options.MaxUploadSpeed,
                    UploadChunkSize = _options.UploadChunkSize,
                    ResumableThreshold = _options.ResumableThreshold,
                    SearchLimit = _options.SearchLimit,
                    MaxConcurrentDownloads = _options.MaxConcurrentDownloads,
                    MaxDownloadsPerUser = _options.MaxDownloadsPerUser,
                    MaxQueuedDownloads = _options.MaxQueuedDownloads,
                    DownloadQueueTimeoutSeconds = _options.DownloadQueueTimeoutSeconds,
                    MaxConcurrentUploads = _options.MaxConcurrentUploads,
                    MaxUploadsPerUser = _options.MaxUploadsPerUser,
                    MaxQueuedUploads = _options.MaxQueuedUploads,
                    UploadQueueTimeoutSeconds = _options.UploadQueueTimeoutSeconds
                },
                Ddns = BuildDdns(),
                Behavior = new BehaviorDto
                {
                    AllowAnonymousRead = _options.AllowAnonymousRead,
                    FollowSymlinks = _options.FollowSymlinks,
                    ServeHtmlInline = _options.ServeHtmlInline,
                    TokenLifetimeDays = _options.TokenLifetimeDays,
                    UploadSessionHours = _options.UploadSessionHours,
                    AuditEnabled = _options.AuditEnabled,
                    RateLimitPerMinute = _options.RateLimitPerMinute
                },
                Persistence = new PersistenceDto
                {
                    SaveDataSettings = _options.SaveDataSettings,
                    SaveUserSettings = _options.SaveUserSettings,
                    SettingsFile = _store.Path
                },
                Users = users
            };
        }

        private List<string> BuildWarnings()
        {
            var warnings = new List<string>();

            if (_accounts.IsDefaultPassword)
                warnings.Add("管理员口令仍为出厂默认值 admin，任何能访问本机的人都可登录。");

            if (_accounts.UsesPlaintextPassword)
                warnings.Add("管理员口令以明文保存在配置文件中，建议在设置页重新设置一次口令。");

            if (!_runtime.HttpsActive)
                warnings.Add("未启用 HTTPS：局域网内口令与文件内容以明文传输，同网段可被嗅探。");

            if (!_options.AuditEnabled)
                warnings.Add("审计日志已关闭：文件被删改后将无法追溯是谁做的。");

            if (!_options.LoginLockoutEnabled)
                warnings.Add("登录失败锁定已关闭：攻击者可以无限次尝试口令。");

            if (_accounts.Anonymous.MaxAccess.HasFlag(Access.Write))
                warnings.Add("匿名访客拥有写权限：任何能访问本机的人都能上传或覆盖文件。");

            return warnings;
        }

        private static string? SecretOf(AccountOptions? options)
        {
            if (options == null) return null;
            if (!string.IsNullOrWhiteSpace(options.PasswordHash)) return options.PasswordHash;
            return string.IsNullOrEmpty(options.Password) ? null : options.Password;
        }

        private static List<RuleDto> ToRules(List<PathRuleOptions>? rules)
        {
            var list = new List<RuleDto>();
            foreach (var rule in rules ?? new List<PathRuleOptions>())
                list.Add(new RuleDto { Path = rule.Path, Access = rule.Access });

            if (list.Count == 0) list.Add(new RuleDto { Path = "/", Access = "none" });
            return list;
        }

        public static string HttpsModeOf(HfsOptions options)
        {
            if (!options.HttpsEnabled) return "off";
            return options.HttpsOnly ? "https-only" : "both";
        }

        private DdnsDto BuildDdns()
        {
            var status = _ddns?.Snapshot();
            return new DdnsDto
            {
                Enabled = _options.DdnsEnabled,
                UpdateUrl = _options.DdnsUpdateUrl ?? string.Empty,
                IntervalMinutes = _options.DdnsIntervalMinutes,
                LastSuccess = status?.LastSuccess ?? false,
                LastStatus = status?.Status ?? "尚未运行",
                LastDetail = status?.Detail ?? string.Empty,
                LastRunAt = status?.LastRunAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
            };
        }
    }
}
