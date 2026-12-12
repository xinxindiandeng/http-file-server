using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using HFS.Bootstrapper.Security;
using HFS.Core;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 运行时设置的落盘层。
    /// <para>
    /// 为什么不直接改 appsettings.json：那份文件是"出厂配置 + 部署者手写的东西"，
    /// 由程序回写会把注释、键顺序、以及用户刻意留空的字段一起搅乱；更糟的是
    /// 发布目录里的 appsettings.json 有时是只读的（容器镜像、Program Files），
    /// 写失败会让整个"保存"操作变成半成功。
    /// </para>
    /// <para>
    /// 所以另起一个覆盖层 <c>hfs-settings.json</c>：启动时加在 appsettings.json 之后、
    /// 环境变量之前——环境变量仍然最高优先级，容器部署的行为不变。
    /// 文件只写"用户真的在界面上改过"的那部分，删掉它即回到出厂配置。
    /// </para>
    /// </summary>
    public sealed class SettingsStore
    {
        public const string DefaultFileName = "hfs-settings.json";

        private readonly HfsOptions _options;
        private readonly object _gate = new();

        public SettingsStore(HfsOptions options)
        {
            _options = options;
            Path = ResolvePath(options.SettingsFile);
        }

        /// <summary>设置文件绝对路径</summary>
        public string Path { get; }

        public static string ResolvePath(string? configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return System.IO.Path.GetFullPath(configured);

            var target = HfsPaths.Get(DefaultFileName);
            var legacy = System.IO.Path.Combine(AppContext.BaseDirectory, DefaultFileName);
            if (!System.IO.File.Exists(target) && System.IO.File.Exists(legacy))
            {
                try { System.IO.File.Move(legacy, target); }
                catch (System.Exception e) when (e is System.IO.IOException or System.UnauthorizedAccessException) { }

                // 搬不动就继续读旧位置：读不到用户配置比"配置没归位"严重得多
                if (!System.IO.File.Exists(target)) return legacy;
            }
            return target;
        }

        /// <summary>
        /// 保存设置。两个开关分别管"服务与数据"和"账号与权限"——
        /// 只关掉其中一个时，文件里另一半内容保持原样，不会被清空。
        /// </summary>
        /// <returns>实际写入的绝对路径</returns>
        public string Save(bool includeData, bool includeUsers)
        {
            if (!includeData && !includeUsers) return Path;

            lock (_gate)
            {
                var root = ReadDocument();
                var hfs = root["Hfs"] as JsonObject ?? new JsonObject();
                root["Hfs"] = hfs;

                if (includeData) WriteData(hfs);
                if (includeUsers) WriteUsers(hfs);

                WriteAtomically(root);
                return Path;
            }
        }

        /// <summary>
        /// 只写两个"是否保存"开关本身。
        /// <para>
        /// 关掉"保存设置"之后，用户仍然希望这次关掉的动作被记住（否则重启就自动又打开了，
        /// 用户会觉得开关坏了）。而其它数据确实不该落盘——所以单独给一条最小写入路径，
        /// 而不是在关掉开关时偷偷把整份配置写一遍。
        /// </para>
        /// </summary>
        public void SaveFlags()
        {
            lock (_gate)
            {
                var root = ReadDocument();
                var hfs = root["Hfs"] as JsonObject ?? new JsonObject();
                root["Hfs"] = hfs;

                hfs["SaveDataSettings"] = _options.SaveDataSettings;
                hfs["SaveUserSettings"] = _options.SaveUserSettings;

                WriteAtomically(root);
            }
        }

        private JsonObject ReadDocument()
        {
            if (!File.Exists(Path)) return new JsonObject();

            try
            {
                var text = File.ReadAllText(Path);
                if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
                return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                // 文件坏了：不阻断保存（否则用户永远修不好它），但保留一份备份，别把证据抹掉
                TryBackupCorruptFile();
                return new JsonObject();
            }
        }

        private void TryBackupCorruptFile()
        {
            try
            {
                var backup = Path + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                File.Copy(Path, backup, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 备份失败就算了，主流程继续
            }
        }

        private void WriteAtomically(JsonObject root)
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var json = root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            // 先写临时文件再替换：写到一半被强杀会留下半份 JSON，
            // 下次启动解析失败 → 用户的所有设置"莫名消失"。
            //
            // 临时文件名必须唯一：多开（两个实例指向同一个设置文件）时，
            // 固定的 ".tmp" 会让两个进程抢同一个文件，冲突表现为
            // IOException(Access denied / being used) → 用户看到随机 403/500。
            // 加进程号与随机后缀后，各自写各自的临时文件，只剩最后一步 rename 需要互斥。
            var temp = Path + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                MoveWithRetry(temp, Path);
            }
            finally
            {
                // rename 成功后临时文件已不存在；失败时留着会污染目录
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }

        /// <summary>
        /// rename 覆盖目标。Windows 上目标文件正被另一个进程读取时会短暂报共享冲突，
        /// 这不是"失败"，等几十毫秒再试即可——直接抛出去会变成一次虚假的保存失败。
        /// </summary>
        private static void MoveWithRetry(string from, string to)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(from, to, overwrite: true);
                    return;
                }
                catch (Exception e) when (attempt < 8 && e is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
        }

        // ---------------------------------------------------------------- 数据节

        private void WriteData(JsonObject hfs)
        {
            hfs["RootPath"] = _options.RootPath;
            hfs["Port"] = _options.Port;
            hfs["BindAddress"] = _options.BindAddress;
            hfs["PublicHost"] = _options.PublicHost ?? string.Empty;

            var virtualHosts = new JsonArray();
            foreach (var virtualHost in _options.VirtualHosts ?? new List<string>()) virtualHosts.Add(virtualHost);
            hfs["VirtualHosts"] = virtualHosts;

            var proxies = new JsonArray();
            foreach (var proxy in _options.TrustedProxies ?? new List<string>()) proxies.Add(proxy);
            hfs["TrustedProxies"] = proxies;

            hfs["DdnsEnabled"] = _options.DdnsEnabled;
            hfs["DdnsUpdateUrl"] = _options.DdnsUpdateUrl ?? string.Empty;
            hfs["DdnsIntervalMinutes"] = _options.DdnsIntervalMinutes;

            hfs["HttpsEnabled"] = _options.HttpsEnabled;
            hfs["HttpsOnly"] = _options.HttpsOnly;
            hfs["HttpsPort"] = _options.HttpsPort;
            hfs["UseHttpsRedirection"] = _options.UseHttpsRedirection;
            hfs["CertificatePath"] = _options.CertificatePath ?? string.Empty;
            hfs["CertificatePassword"] = _options.CertificatePassword ?? string.Empty;

            hfs["TokenLifetimeDays"] = _options.TokenLifetimeDays;
            hfs["FollowSymlinks"] = _options.FollowSymlinks;
            hfs["ServeHtmlInline"] = _options.ServeHtmlInline;
            hfs["MaxUploadBytes"] = _options.MaxUploadBytes;
            hfs["SearchLimit"] = _options.SearchLimit;
            hfs["AllowAnonymousRead"] = _options.AllowAnonymousRead;

            hfs["MaxDownloadSpeed"] = _options.MaxDownloadSpeed;
            hfs["MaxUploadSpeed"] = _options.MaxUploadSpeed;
            hfs["MaxConcurrentDownloads"] = _options.MaxConcurrentDownloads;
            hfs["MaxDownloadsPerUser"] = _options.MaxDownloadsPerUser;
            hfs["MaxQueuedDownloads"] = _options.MaxQueuedDownloads;
            hfs["DownloadQueueTimeoutSeconds"] = _options.DownloadQueueTimeoutSeconds;
            hfs["MaxConcurrentUploads"] = _options.MaxConcurrentUploads;
            hfs["MaxUploadsPerUser"] = _options.MaxUploadsPerUser;
            hfs["MaxQueuedUploads"] = _options.MaxQueuedUploads;
            hfs["UploadQueueTimeoutSeconds"] = _options.UploadQueueTimeoutSeconds;

            hfs["UploadChunkSize"] = _options.UploadChunkSize;
            hfs["UploadSessionHours"] = _options.UploadSessionHours;
            hfs["ResumableThreshold"] = _options.ResumableThreshold;

            hfs["LoginLockoutEnabled"] = _options.LoginLockoutEnabled;
            hfs["LoginLockoutThreshold"] = _options.LoginLockoutThreshold;
            hfs["LoginLockoutMinutes"] = _options.LoginLockoutMinutes;
            hfs["RateLimitPerMinute"] = _options.RateLimitPerMinute;
            hfs["AuditEnabled"] = _options.AuditEnabled;

            hfs["SaveDataSettings"] = _options.SaveDataSettings;
            hfs["SaveUserSettings"] = _options.SaveUserSettings;

            // JwtSecret 刻意不写：密钥由 JwtKeyProvider 单独落到 hfs-jwt.key，
            // 写进设置文件等于把它复制一份到更容易被读走的地方。
            var mounts = new JsonArray();
            foreach (var folder in _options.VirtualFolders ?? new List<VirtualFolderOptions>())
            {
                mounts.Add(new JsonObject
                {
                    ["Name"] = folder.Name,
                    ["Path"] = folder.Path
                });
            }
            hfs["VirtualFolders"] = mounts;
        }

        // ---------------------------------------------------------------- 账号节

        private void WriteUsers(JsonObject hfs)
        {
            var admin = _options.AdminUser ?? new AccountOptions();

            hfs["AdminUser"] = new JsonObject
            {
                ["Username"] = admin.Username,
                // 只写哈希。明文口令一旦从配置里读进来，就在这里被换成品等于哈希的存储形态；
                // 保留 Password 字段会让"明文写回磁盘"这件事变成静默的默认行为。
                ["PasswordHash"] = EnsureHash(admin),
                ["Password"] = string.Empty,
                ["PasswordVersion"] = admin.PasswordVersion
            };

            var users = new JsonArray();
            foreach (var user in _options.Users ?? new List<AccountOptions>())
            {
                if (string.IsNullOrWhiteSpace(user.Username)) continue;

                var rules = new JsonArray();
                foreach (var rule in user.Permissions ?? new List<PathRuleOptions>())
                {
                    rules.Add(new JsonObject
                    {
                        ["Path"] = rule.Path,
                        ["Access"] = rule.Access
                    });
                }

                users.Add(new JsonObject
                {
                    ["Username"] = user.Username,
                    ["PasswordHash"] = EnsureHash(user),
                    ["Password"] = string.Empty,
                    ["PasswordVersion"] = user.PasswordVersion,
                    ["Permissions"] = rules
                });
            }

            hfs["Users"] = users;
        }

        /// <summary>
        /// 取出账号的口令哈希；若原本是明文，就地转成 PBKDF2 并写回内存配置。
        /// 这样"在设置页保存一次"就把明文升级成哈希，用户不需要知道 PBKDF2 是什么。
        /// </summary>
        private static string EnsureHash(AccountOptions account)
        {
            if (!string.IsNullOrWhiteSpace(account.PasswordHash)) return account.PasswordHash!;

            if (string.IsNullOrEmpty(account.Password)) return string.Empty;

            var hash = PasswordHasher.Hash(account.Password);
            account.PasswordHash = hash;
            account.Password = null;
            return hash;
        }
    }
}
