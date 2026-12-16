using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Core.Transfers;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 设置写操作：校验通过后逐项落值 → 重建派生状态 → 记录待重启项 → 落盘 → 审计。
    /// 固定顺序写在一处，避免“改了权限但鉴权还在用旧表”这类不一致。
    /// </summary>
    internal sealed class SettingsUpdater
    {
        private readonly HfsOptions _options;
        private readonly AccountStore _accounts;
        private readonly SettingsStore _store;
        private readonly ServerRuntime _runtime;
        private readonly AuditLog _audit;
        private readonly DownloadScheduler? _downloads;
        private readonly UploadScheduler? _uploads;
        private readonly FileSystemService? _files;
        private readonly SettingsValidator _validator;

        public SettingsUpdater(
            HfsOptions options, AccountStore accounts, SettingsStore store, ServerRuntime runtime,
            AuditLog audit, SettingsValidator validator, DownloadScheduler? downloads,
            UploadScheduler? uploads, FileSystemService? files)
        {
            _options = options;
            _accounts = accounts;
            _store = store;
            _runtime = runtime;
            _audit = audit;
            _validator = validator;
            _downloads = downloads;
            _uploads = uploads;
            _files = files;
        }

        public SettingsResult Update(UpdateSettingsRequest request, string actor, string? ip)
        {
            if (request == null) return SettingsResult.Fail("请求体为空");

            var result = new SettingsResult();

            // 先解析候选根目录（纯路径计算，不碰磁盘）：校验相对挂载要用它作为解析根，
            // 否则会出现“按旧根校验通过、重启后按新根挂载失败”
            string? resolvedRoot = null;
            if (request.RootPath is { } newRoot && !SettingsPaths.SamePath(newRoot, _options.RootPath))
            {
                try
                {
                    // 与启动期保持同一规则：相对路径基于数据目录，而不是进程当前工作目录
                    resolvedRoot = Path.GetFullPath(Path.IsPathRooted(newRoot)
                        ? newRoot
                        : HfsPaths.Get(newRoot));
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return SettingsResult.Fail("共享目录路径不合法：" + e.Message);
                }
            }

            var problems = _validator.Validate(request, resolvedRoot);
            if (problems.Count > 0) return SettingsResult.Fail(string.Join("；", problems));

            // 可能失败的预检必须在任何字段落值之前完成：校验通过不代表路径/目录可用，
            // 而中途返回会留下“前几项已经生效但接口说保存失败”的半套配置。
            if (resolvedRoot != null)
            {
                if (File.Exists(resolvedRoot))
                {
                    // 目录被指向一个文件：服务会因为“根目录不是目录”在每个请求上失败
                    return SettingsResult.Fail("共享目录指向了一个文件，请填写目录路径");
                }

                try
                {
                    Directory.CreateDirectory(resolvedRoot);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return SettingsResult.Fail("无法创建共享目录：" + e.Message);
                }
            }

            var publicHostChanged = false;
            var normalizedPublicHost = string.Empty;
            if (request.PublicHost is { } newHost)
            {
                if (!SettingsPaths.TryNormalizePublicHost(newHost, out normalizedPublicHost, out var publicHostError))
                    return SettingsResult.Fail(publicHostError!);

                publicHostChanged = !string.Equals(
                    normalizedPublicHost, _options.PublicHost ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            void Track(string key, Action apply)
            {
                apply();
                result.Changed.Add(key);
            }

            if (resolvedRoot != null)
                Track("rootPath", () => _options.RootPath = resolvedRoot);

            // 挂载相对路径按本次生效的根解析，并固化成绝对路径：运行期的“保存即挂载”
            // 与重启后的启动挂载读的是同一份物理路径，不会再因为换根而各解析一次
            var mountRoot = resolvedRoot ?? SettingsPaths.ResolveMountRoot(_runtime, _options);
            List<VirtualFolderOptions>? nextFolders = null;
            if (request.VirtualFolders is { } newFolders)
            {
                nextFolders = newFolders
                    .Where(v => v != null)
                    .Select(v => new VirtualFolderOptions
                    {
                        Name = v.Name.Trim(),
                        Path = SettingsPaths.ResolveMountPathUnder(mountRoot, v.Path)
                    })
                    .ToList();
            }
            else if (resolvedRoot != null && _options.VirtualFolders is { Count: > 0 })
            {
                nextFolders = _options.VirtualFolders
                    .Select(v => new VirtualFolderOptions
                    {
                        Name = v.Name,
                        Path = SettingsPaths.ResolveMountPathUnder(mountRoot, v.Path)
                    })
                    .ToList();
            }

            if (nextFolders != null)
            {
                var current = _options.VirtualFolders ?? new List<VirtualFolderOptions>();
                var unchanged = current.Count == nextFolders.Count
                    && current.Zip(nextFolders).All(pair =>
                        string.Equals(pair.First.Name, pair.Second.Name, StringComparison.OrdinalIgnoreCase)
                        && SettingsPaths.SamePath(pair.First.Path, pair.Second.Path));

                if (!unchanged)
                {
                    Track("virtualFolders", () =>
                    {
                        _options.VirtualFolders = nextFolders;

                        // 挂载表是原子替换的，所以额外路径属于“保存即生效”，
                        // 不必进重启清单——改个共享目录还要重启服务，体验上说不通
                        var mountProblems = _files?.SetMounts(nextFolders.Select(v => new VirtualMount(v.Name, v.Path)))
                                            ?? Array.Empty<string>();
                        foreach (var problem in mountProblems) result.Warnings.Add(problem);
                    });
                }
            }

            if (request.Port is { } newPort && newPort != _options.Port)
                Track("port", () => _options.Port = newPort);

            if (request.BindAddress is { } newBind && !string.Equals(newBind.Trim(), _options.BindAddress, StringComparison.Ordinal))
            {
                // 校验与启动期共用 BindAddressParser（SettingsValidator 已跑过），
                // 这里只做落值，不再维护第二份解析
                Track("bindAddress", () => _options.BindAddress = newBind.Trim());
            }

            if (publicHostChanged)
            {
                _options.PublicHost = normalizedPublicHost;

                // 域名只参与“地址展示与分享链接”的字符串拼接，一个 socket 都不碰，
                // 所以它不该要求重启。立刻按同一套规则重算对外地址，
                // 免得出现“概览已显示新域名、分享链接还是老 IP”。
                _runtime.PublicUrls = HfsWebHost.ApplyPublicHost(_runtime.Urls, normalizedPublicHost);
                result.Changed.Add("publicHost");
            }

            if (request.HttpsMode is { } newMode)
            {
                var wasMode = SettingsSnapshotReader.HttpsModeOf(_options);
                Track("httpsMode", () =>
                {
                    _options.HttpsEnabled = newMode is "both" or "https-only";
                    _options.HttpsOnly = newMode == "https-only";
                    // off / https-only 下跳转没有意义：切走模式时一并关掉，
                    // 不把“运行时会被忽略”的冲突值留在配置里
                    if (newMode != "both" && _options.UseHttpsRedirection)
                    {
                        _options.UseHttpsRedirection = false;
                        if (!result.Changed.Contains("useHttpsRedirection"))
                            result.Changed.Add("useHttpsRedirection");
                    }
                });

                // 模式没变就不算改动，避免“点保存就提示重启”
                if (wasMode == newMode) result.Changed.Remove("httpsMode");
            }

            if (request.HttpsPort is { } newHttpsPort && newHttpsPort != _options.HttpsPort)
                Track("httpsPort", () => _options.HttpsPort = newHttpsPort);

            if (request.UseHttpsRedirection is { } redirect && redirect != _options.UseHttpsRedirection)
                Track("useHttpsRedirection", () => _options.UseHttpsRedirection = redirect);

            if (request.CertificatePath is { } certPath
                && !string.Equals(certPath.Trim(), _options.CertificatePath ?? string.Empty, StringComparison.Ordinal))
            {
                Track("certificatePath", () => _options.CertificatePath = certPath.Trim());
            }

            if (!string.IsNullOrEmpty(request.CertificatePassword)
                && !string.Equals(request.CertificatePassword, _options.CertificatePassword, StringComparison.Ordinal))
            {
                Track("certificatePassword", () => _options.CertificatePassword = request.CertificatePassword);
            }

            if (request.MaxUploadBytes is { } maxUpload && maxUpload != _options.MaxUploadBytes)
                Track("maxUploadBytes", () => _options.MaxUploadBytes = maxUpload);

            if (request.MaxDownloadSpeed is { } downloadSpeed && downloadSpeed != _options.MaxDownloadSpeed)
                Track("maxDownloadSpeed", () => _options.MaxDownloadSpeed = downloadSpeed);

            if (request.MaxUploadSpeed is { } uploadSpeed && uploadSpeed != _options.MaxUploadSpeed)
                Track("maxUploadSpeed", () => _options.MaxUploadSpeed = uploadSpeed);

            if (request.MaxConcurrentDownloads is { } concurrencyValue
                && concurrencyValue != _options.MaxConcurrentDownloads)
            {
                Track("maxConcurrentDownloads", () => _options.MaxConcurrentDownloads = concurrencyValue);
            }

            if (request.MaxDownloadsPerUser is { } perUserValue
                && perUserValue != _options.MaxDownloadsPerUser)
            {
                Track("maxDownloadsPerUser", () => _options.MaxDownloadsPerUser = perUserValue);
            }

            if (request.MaxQueuedDownloads is { } queuedValue
                && queuedValue != _options.MaxQueuedDownloads)
            {
                Track("maxQueuedDownloads", () => _options.MaxQueuedDownloads = queuedValue);
            }

            if (request.DownloadQueueTimeoutSeconds is { } timeoutValue
                && timeoutValue != _options.DownloadQueueTimeoutSeconds)
            {
                Track("downloadQueueTimeoutSeconds", () => _options.DownloadQueueTimeoutSeconds = timeoutValue);
            }

            if (request.MaxConcurrentUploads is { } uploadConcurrency
                && uploadConcurrency != _options.MaxConcurrentUploads)
            {
                Track("maxConcurrentUploads", () => _options.MaxConcurrentUploads = uploadConcurrency);
            }

            if (request.MaxUploadsPerUser is { } uploadPerUser
                && uploadPerUser != _options.MaxUploadsPerUser)
            {
                Track("maxUploadsPerUser", () => _options.MaxUploadsPerUser = uploadPerUser);
            }

            if (request.MaxQueuedUploads is { } uploadQueued
                && uploadQueued != _options.MaxQueuedUploads)
            {
                Track("maxQueuedUploads", () => _options.MaxQueuedUploads = uploadQueued);
            }

            if (request.UploadQueueTimeoutSeconds is { } uploadTimeout
                && uploadTimeout != _options.UploadQueueTimeoutSeconds)
            {
                Track("uploadQueueTimeoutSeconds", () => _options.UploadQueueTimeoutSeconds = uploadTimeout);
            }

            if (request.UploadChunkSize is { } chunkSize && chunkSize != _options.UploadChunkSize)
                Track("uploadChunkSize", () => _options.UploadChunkSize = chunkSize);

            if (request.ResumableThreshold is { } resumable && resumable != _options.ResumableThreshold)
                Track("resumableThreshold", () => _options.ResumableThreshold = resumable);

            if (request.SearchLimit is { } searchLimit && searchLimit != _options.SearchLimit)
                Track("searchLimit", () => _options.SearchLimit = searchLimit);

            if (request.AllowAnonymousRead is { } anonymousRead && anonymousRead != _options.AllowAnonymousRead)
                Track("allowAnonymousRead", () => _options.AllowAnonymousRead = anonymousRead);

            if (request.FollowSymlinks is { } symlinks && symlinks != _options.FollowSymlinks)
                Track("followSymlinks", () => _options.FollowSymlinks = symlinks);

            if (request.TrustedProxies is { } proxies)
            {
                var normalized = proxies
                    .Select(item => (item ?? string.Empty).Trim())
                    .Where(item => item.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var current = _options.TrustedProxies ?? new List<string>();
                if (!normalized.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
                    Track("trustedProxies", () => _options.TrustedProxies = normalized);
            }

            if (request.VirtualHosts is { } virtualHosts)
            {
                var normalized = VirtualHostRule.Normalize(virtualHosts);
                var current = _options.VirtualHosts ?? new List<string>();
                if (!normalized.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
                    Track("virtualHosts", () => _options.VirtualHosts = normalized);
            }

            if (request.DdnsEnabled is { } ddnsEnabled && ddnsEnabled != _options.DdnsEnabled)
                Track("ddnsEnabled", () => _options.DdnsEnabled = ddnsEnabled);

            if (request.DdnsUpdateUrl is { } ddnsUrl)
            {
                var trimmed = ddnsUrl.Trim();
                if (!string.Equals(trimmed, _options.DdnsUpdateUrl ?? string.Empty, StringComparison.Ordinal))
                    Track("ddnsUpdateUrl", () => _options.DdnsUpdateUrl = trimmed);
            }

            if (request.DdnsIntervalMinutes is { } ddnsInterval && ddnsInterval != _options.DdnsIntervalMinutes)
                Track("ddnsIntervalMinutes", () => _options.DdnsIntervalMinutes = ddnsInterval);

            if (request.ServeHtmlInline is { } html && html != _options.ServeHtmlInline)
                Track("serveHtmlInline", () => _options.ServeHtmlInline = html);

            if (request.TokenLifetimeDays is { } tokenDays && tokenDays != _options.TokenLifetimeDays)
                Track("tokenLifetimeDays", () => _options.TokenLifetimeDays = tokenDays);

            if (request.UploadSessionHours is { } sessionHours && sessionHours != _options.UploadSessionHours)
                Track("uploadSessionHours", () => _options.UploadSessionHours = sessionHours);

            if (request.AuditEnabled is { } audit && audit != _options.AuditEnabled)
                Track("auditEnabled", () => _options.AuditEnabled = audit);

            if (request.RateLimitPerMinute is { } rpmValue && rpmValue != _options.RateLimitPerMinute)
                Track("rateLimitPerMinute", () => _options.RateLimitPerMinute = rpmValue);

            if (request.LoginLockoutEnabled is { } lockEnabled && lockEnabled != _options.LoginLockoutEnabled)
                Track("loginLockoutEnabled", () => _options.LoginLockoutEnabled = lockEnabled);

            if (request.LoginLockoutThreshold is { } lockThresholdValue && lockThresholdValue != _options.LoginLockoutThreshold)
                Track("loginLockoutThreshold", () => _options.LoginLockoutThreshold = lockThresholdValue);

            if (request.LoginLockoutMinutes is { } lockMinutesValue && lockMinutesValue != _options.LoginLockoutMinutes)
                Track("loginLockoutMinutes", () => _options.LoginLockoutMinutes = lockMinutesValue);

            var saveDataFlagChanged = false;
            if (request.SaveDataSettings is { } saveData && saveData != _options.SaveDataSettings)
            {
                _options.SaveDataSettings = saveData;
                saveDataFlagChanged = true;
                result.Changed.Add("saveDataSettings");
            }

            if (request.SaveUserSettings is { } saveUsers && saveUsers != _options.SaveUserSettings)
            {
                _options.SaveUserSettings = saveUsers;
                result.Changed.Add("saveUserSettings");
            }

            // ---------------------------------------------------------- 派生状态

            // 匿名权限表与 AllowAnonymousRead 绑在一起，改完必须重建
            if (result.Changed.Contains("allowAnonymousRead")) _accounts.Reload();

            // 并发限额是热生效的：改完立刻推给调度器，已经在传的不动，后续请求按新限额放行。
            if (result.Changed.Exists(key => key is "maxConcurrentDownloads" or "maxDownloadsPerUser"
                    or "maxQueuedDownloads" or "downloadQueueTimeoutSeconds"))
            {
                _downloads?.UpdateLimits(new TransferLimits
                {
                    MaxConcurrent = _options.MaxConcurrentDownloads,
                    MaxPerUser = _options.MaxDownloadsPerUser,
                    MaxQueued = _options.MaxQueuedDownloads,
                    QueueTimeoutSeconds = _options.DownloadQueueTimeoutSeconds,
                });
            }

            if (result.Changed.Exists(key => key is "maxConcurrentUploads" or "maxUploadsPerUser"
                    or "maxQueuedUploads" or "uploadQueueTimeoutSeconds"))
            {
                _uploads?.UpdateLimits(new TransferLimits
                {
                    MaxConcurrent = _options.MaxConcurrentUploads,
                    MaxPerUser = _options.MaxUploadsPerUser,
                    MaxQueued = _options.MaxQueuedUploads,
                    QueueTimeoutSeconds = _options.UploadQueueTimeoutSeconds,
                });
            }

            AddRestartRequirements(result);

            // ---------------------------------------------------------- 落盘

            var saved = PersistData(result.Changed, saveDataFlagChanged);
            result.Saved = saved;

            if (result.Changed.Count == 0)
            {
                // 什么都没变：不写盘、不记审计，但也不是错误
                return result;
            }

            _audit.Write("settings.change", actor, ip,
                detail: string.Join(",", result.Changed) + (saved ? " | saved" : " | not-saved"));

            return result;
        }

        /// <summary>
        /// 只有一部分设置能热更新。把需要重启的项列出来，页面才能明确告诉用户
        /// “已保存，重启后生效”——而不是让人以为改完立刻变了。
        /// </summary>
        private void AddRestartRequirements(SettingsResult result)
        {
            foreach (var key in result.Changed)
            {
                if (!SettingsRestartCatalog.IsRestartRequired(key)) continue;

                result.RestartRequired.Add(SettingsRestartCatalog.LabelOf(key));
                _runtime.MarkPendingRestart(key);
            }
        }

        private bool PersistData(List<string> changed, bool dataFlagChanged)
        {
            var dataChanged = changed.Any(key => !string.Equals(key, "saveDataSettings", StringComparison.OrdinalIgnoreCase)
                                                 && !string.Equals(key, "saveUserSettings", StringComparison.OrdinalIgnoreCase));

            // 任一保存开关变了都要记住（否则关掉“保存用户设置”后重启又自动变回打开，用户会以为开关坏了）
            var anyFlagChanged = dataFlagChanged
                || changed.Any(key => string.Equals(key, "saveUserSettings", StringComparison.OrdinalIgnoreCase));

            if (dataChanged && _options.SaveDataSettings)
            {
                _store.Save(includeData: true, includeUsers: false);
                return true;
            }

            // 只写开关本身，不把其它数据顺带落盘
            if (anyFlagChanged)
            {
                _store.SaveFlags();
                return true;
            }

            return false;
        }

        /// <summary>
        /// 证书上传成功后应用：与 <see cref="Update"/> 共用待重启登记、保存开关与审计，
        /// 控制器不再自己改 options 字段绕过统一通道。
        /// </summary>
        /// <returns>是否真的写入了设置文件</returns>
        public bool ApplyUploadedCertificate(
            string certificatePath, string? password, string detail, string actor, string? ip)
        {
            var enabledNow = !_options.HttpsEnabled;
            _options.CertificatePath = certificatePath;
            _options.CertificatePassword = string.IsNullOrEmpty(password) ? null : password;
            if (enabledNow) _options.HttpsEnabled = true;

            _runtime.MarkPendingRestart("certificatePath");
            if (enabledNow) _runtime.MarkPendingRestart("httpsMode");

            // 证书属于“数据设置”：只有用户开了保存开关才落盘，否则下次启动回到旧证书
            var saved = PersistDataSettings();

            _audit.Write("certificate.upload", actor, ip,
                detail: detail + (saved ? " | saved" : " | not-saved"));

            return saved;
        }

        /// <summary>
        /// 把当前“数据”设置落盘。
        /// 返回是否真的写了文件——没写时调用方要如实告诉用户“仅本次运行有效”。
        /// </summary>
        public bool PersistDataSettings()
        {
            if (!_options.SaveDataSettings) return false;
            _store.Save(includeData: true, includeUsers: false);
            return true;
        }
    }
}
