using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using HFS.Bootstrapper.Security;
using HFS.Core;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 设置写请求的校验。全部校验通过才允许落值——
    /// 边校验边改会在第 5 个字段报错时留下前 4 个已生效的半套配置。
    /// </summary>
    internal sealed class SettingsValidator
    {
        private readonly HfsOptions _options;
        private readonly ServerRuntime _runtime;

        public SettingsValidator(HfsOptions options, ServerRuntime runtime)
        {
            _options = options;
            _runtime = runtime;
        }

        /// <param name="rootOverride">
        /// 本次请求同时要切换的共享根目录（已解析为绝对路径）。非 null 时相对挂载路径按它解析，
        /// 与实际保存后重启生效的根保持同一答案。
        /// </param>
        public List<string> Validate(UpdateSettingsRequest request, string? rootOverride = null)
        {
            var problems = new List<string>();

            if (request.Port is { } port && (port < 1 || port > 65535))
                problems.Add("端口必须在 1–65535 之间");

            if (request.BindAddress is { } bind && !IsValidBind(bind))
                problems.Add("监听地址只能是 *、localhost 或一个合法 IP");

            // PublicHost 也必须在落值前校验：它的解析原本在 SettingsUpdater 中途才做，
            // 失败时前面几个字段已经改完——那正是本类要避免的"半套配置"
            if (request.PublicHost is { } publicHost
                && !SettingsPaths.TryNormalizePublicHost(publicHost, out _, out var publicHostError))
            {
                problems.Add(publicHostError!);
            }

            if (request.HttpsPort is { } httpsPort && (httpsPort < 1 || httpsPort > 65535))
                problems.Add("HTTPS 端口必须在 1–65535 之间");

            if (request.HttpsMode is { } mode && mode is not ("off" or "both" or "https-only"))
                problems.Add("HTTPS 模式只能是 off / both / https-only");

            // 冲突组合不再“存下去但运行时忽略”：只有 both 模式才会装配跳转中间件，
            // 显式要求开启跳转时必须先把模式选对（切走模式时保存会自动关掉跳转，不在这里拦）
            if (request.UseHttpsRedirection == true)
            {
                var effectiveMode = request.HttpsMode ?? SettingsSnapshotReader.HttpsModeOf(_options);
                if (effectiveMode != "both")
                    problems.Add("HTTPS 跳转只在「HTTP + HTTPS」模式下生效；关闭 HTTPS 或仅 HTTPS 时请取消勾选跳转");
            }

            if (request.TrustedProxies is { } proxies)
            {
                foreach (var raw in proxies)
                {
                    var entry = (raw ?? string.Empty).Trim();
                    if (entry.Length == 0) continue;
                    if (!System.Net.IPAddress.TryParse(entry, out _)
                        && !System.Net.IPNetwork.TryParse(entry, out _))
                    {
                        problems.Add("可信代理必须是合法 IP 或 CIDR：" + entry);
                    }
                }
            }

            if (request.VirtualHosts is { } virtualHosts)
                problems.AddRange(VirtualHostRule.Validate(virtualHosts));

            if (request.DdnsUpdateUrl is { } ddnsUrl && !DdnsUrl.TryNormalize(ddnsUrl, out _, out var ddnsUrlError))
                problems.Add(ddnsUrlError!);
            else if (request.DdnsEnabled == true
                && !DdnsUrl.TryNormalize(request.DdnsUpdateUrl ?? _options.DdnsUpdateUrl, out _, out var ddnsMissing))
                problems.Add(ddnsMissing!);

            if (request.DdnsIntervalMinutes is { } ddnsInterval
                && (ddnsInterval < 1 || ddnsInterval > 1440))
            {
                problems.Add("DDNS 更新间隔必须在 1–1440 分钟之间");
            }

            if (request.MaxUploadBytes is < 0)
                problems.Add("上传上限不能为负数");

            if (request.MaxDownloadSpeed is < 0 || request.MaxUploadSpeed is < 0)
                problems.Add("限速不能为负数");

            if (request.MaxConcurrentDownloads is { } maxConcurrent && (maxConcurrent < 0 || maxConcurrent > 256))
                problems.Add("并发下载上限必须在 0–256 之间（0 表示不限）");

            if (request.MaxDownloadsPerUser is { } perUser && (perUser < 0 || perUser > 64))
                problems.Add("每用户并发上限必须在 0–64 之间（0 表示不限）");

            if (request.MaxQueuedDownloads is { } maxQueued && (maxQueued < 0 || maxQueued > 4096))
                problems.Add("排队上限必须在 0–4096 之间（0 表示不限）");

            if (request.DownloadQueueTimeoutSeconds is { } queueTimeout
                && (queueTimeout < 0 || queueTimeout > 600))
            {
                problems.Add("排队超时必须在 0–600 秒之间（0 表示一直等）");
            }

            if (request.MaxConcurrentUploads is { } maxUploadConcurrent
                && (maxUploadConcurrent < 0 || maxUploadConcurrent > 256))
            {
                problems.Add("并发上传上限必须在 0–256 之间（0 表示不限）");
            }

            if (request.MaxUploadsPerUser is { } uploadPerUser && (uploadPerUser < 0 || uploadPerUser > 64))
                problems.Add("每用户上传上限必须在 0–64 之间（0 表示不限）");

            if (request.MaxQueuedUploads is { } maxUploadQueued
                && (maxUploadQueued < 0 || maxUploadQueued > 4096))
            {
                problems.Add("上传排队上限必须在 0–4096 之间（0 表示不限）");
            }

            if (request.UploadQueueTimeoutSeconds is { } uploadQueueTimeout
                && (uploadQueueTimeout < 0 || uploadQueueTimeout > 600))
            {
                problems.Add("上传排队超时必须在 0–600 秒之间（0 表示一直等）");
            }

            if (request.UploadChunkSize is { } chunk && (chunk < 256 * 1024 || chunk > 64 * 1024 * 1024))
                problems.Add("分片大小必须在 256 KB – 64 MB 之间");

            if (request.ResumableThreshold is { } threshold && threshold < 0)
                problems.Add("续传阈值不能为负数");

            if (request.SearchLimit is { } limit && (limit < 1 || limit > 1000))
                problems.Add("搜索条数上限必须在 1–1000 之间");

            if (request.TokenLifetimeDays is { } days && (days < 1 || days > 365))
                problems.Add("令牌有效期必须在 1–365 天之间");

            if (request.UploadSessionHours is { } hours && (hours < 1 || hours > 720))
                problems.Add("上传会话保留时长必须在 1–720 小时之间");

            if (request.RateLimitPerMinute is { } rpm && (rpm < 0 || rpm > 100000))
                problems.Add("每分钟请求上限必须在 0–100000 之间");

            if (request.LoginLockoutThreshold is { } lockThreshold && (lockThreshold < 1 || lockThreshold > 100))
                problems.Add("锁定阈值必须在 1–100 次之间");

            if (request.LoginLockoutMinutes is { } lockMinutes && (lockMinutes < 1 || lockMinutes > 1440))
                problems.Add("锁定时长必须在 1–1440 分钟之间");

            if (request.RootPath is { } root && string.IsNullOrWhiteSpace(root))
                problems.Add("共享目录不能为空");

            ValidateVirtualFolders(request.VirtualFolders, problems, rootOverride);

            // 只改根目录、没带挂载列表时：既有的相对挂载会跟着新根解析，
            // 必须在落值前确认新根下真的有这些目录，否则保存"成功"、重启后挂载消失
            if (request.VirtualFolders == null && rootOverride != null)
                ValidateExistingMountsUnderRoot(rootOverride, problems);

            return problems;
        }

        /// <summary>
        /// 额外共享路径：名字决定 URL 里的第一段，路径决定能访问到哪个磁盘目录。
        /// 两者都在这里挡掉，而不是交给 SetMounts 在运行期“跳过并告警”——
        /// 那种告警只出现在启动日志里，用户保存完看到“成功”，浏览器里却找不到目录。
        /// </summary>
        private void ValidateVirtualFolders(
            List<VirtualFolderWriteDto>? folderList, List<string> problems, string? rootOverride)
        {
            if (folderList == null) return;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mountRoot = rootOverride ?? SettingsPaths.ResolveMountRoot(_runtime, _options);

            for (var i = 0; i < folderList.Count; i++)
            {
                var item = folderList[i];
                var name = (item?.Name ?? string.Empty).Trim();
                var label = name.Length > 0 ? "「" + name + "」" : "第 " + (i + 1) + " 条";

                if (name.Length == 0)
                {
                    problems.Add("共享路径" + label + "缺少名字");
                    continue;
                }

                if (name is "." or ".." || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                    problems.Add("共享路径名字" + label + "不能包含 / \\ : * ? \" < > |");
                else if (name.Length > 100)
                    problems.Add("共享路径名字" + label + "过长（最多 100 个字符）");
                else if (name.Trim() != name)
                    problems.Add("共享路径名字" + label + "首尾不能有空格");
                else if (!names.Add(name))
                    problems.Add("共享路径名字" + label + "重复了");
                else if (Directory.Exists(Path.Combine(mountRoot, name)))
                {
                    // 挂载点优先于同名真实目录（ResolveTarget 先查 mounts），
                    // 允许重名等于把根目录下那个真目录“变没了”，且没有任何提示
                    problems.Add("共享路径名字" + label + "与根目录下已有目录同名，换个名字以免被遮蔽");
                }

                var physical = (item?.Path ?? string.Empty).Trim();
                if (physical.Length == 0)
                {
                    problems.Add("共享路径" + label + "没有填写磁盘路径");
                    continue;
                }

                var resolved = SettingsPaths.ResolveMountPathUnder(mountRoot, physical);
                if (!Directory.Exists(resolved))
                    problems.Add("共享路径" + label + "指向的目录不存在：" + resolved);
            }
        }

        private void ValidateExistingMountsUnderRoot(string newRoot, List<string> problems)
        {
            foreach (var folder in _options.VirtualFolders ?? new List<VirtualFolderOptions>())
            {
                var physical = (folder.Path ?? string.Empty).Trim();
                if (physical.Length == 0 || Path.IsPathRooted(physical)) continue;

                var resolved = SettingsPaths.ResolveMountPathUnder(newRoot, physical);
                if (!Directory.Exists(resolved))
                {
                    problems.Add("共享路径「" + folder.Name + "」按新的共享目录解析为 " + resolved
                        + "，但该目录不存在；请先把目录放到新位置，或把该路径改为绝对路径");
                }
            }
        }

        /// <summary>
        /// 与启动期共用 <see cref="BindAddressParser"/>：两边各写一份判断，
        /// 迟早出现"能保存但启动失败"（或反过来）的漂移。
        /// </summary>
        public static bool IsValidBind(string bind)
        {
            if (string.IsNullOrWhiteSpace(bind)) return false;
            return BindAddressParser.TryParse(bind, out _, out _);
        }

        public static bool IsValidUsername(string name)
        {
            if (name.Length is 0 or > 64) return false;
            foreach (var ch in name)
            {
                if (ch is '/' or '\\' or ':' or '|' or '<' or '>' or '"' or '*' or '?') return false;
                if (char.IsControl(ch)) return false;
            }
            return true;
        }

        public static string? NormalizeVirtualPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            var value = path.Replace('\\', '/').Trim();
            if (!value.StartsWith('/')) value = "/" + value;
            if (value.Length > 1) value = value.TrimEnd('/');

            foreach (var segment in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "." || segment == "..") return null;
            }

            return value;
        }

        public static bool IsValidAccessText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            foreach (var raw in text.Split(new[] { ',', ' ', '|', '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim().ToLowerInvariant();
                if (token is not ("read" or "write" or "delete" or "all" or "none" or "r" or "w" or "d" or "full" or "*"))
                    return false;
            }
            return true;
        }
    }
}
