using System;
using System.Collections.Generic;
using System.IO;
using HFS.Bootstrapper.Security;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>重启项键名 → 用户能看懂的中文标签。快照与保存结果共用同一份。</summary>
    internal static class SettingsRestartCatalog
    {
        private static readonly Dictionary<string, string> Labels =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["rootPath"] = "共享目录",
                ["port"] = "HTTP 端口",
                ["bindAddress"] = "监听地址",
                ["trustedProxies"] = "可信反向代理",
                ["httpsMode"] = "HTTPS 模式",
                ["httpsPort"] = "HTTPS 端口",
                ["useHttpsRedirection"] = "HTTPS 跳转",
                ["certificatePath"] = "证书路径",
                ["certificatePassword"] = "证书口令",
                ["maxUploadBytes"] = "上传大小上限",
                ["followSymlinks"] = "符号链接跟随",
                ["uploadSessionHours"] = "上传会话保留时长",
                ["rateLimitPerMinute"] = "请求频率上限",
                ["tokenLifetimeDays"] = "令牌有效期"
            };

        public static bool IsRestartRequired(string key) => Labels.ContainsKey(key);

        public static string LabelOf(string key)
            => Labels.TryGetValue(key, out var label) ? label : key;
    }

    /// <summary>共享目录相关路径解析。校验、快照、挂载必须用同一套规则。</summary>
    internal static class SettingsPaths
    {
        /// <summary>
        /// 当前生效的共享根目录（绝对路径）。
        /// <para>
        /// 以配置里的 <c>options.RootPath</c> 为准：改根目录保存后运行期仍用旧根、重启才换新根，
        /// 而挂在磁盘上的挂载路径（校验、Exists、保存）要对应“重启后真正生效的根”，
        /// 否则先保存新根、下次再存相对挂载时仍会按旧根解析。为空时才回落到运行态值。
        /// </para>
        /// </summary>
        public static string ResolveMountRoot(ServerRuntime runtime, HfsOptions options)
        {
            var root = options.RootPath;
            if (string.IsNullOrWhiteSpace(root)) root = runtime.RootPath;
            try
            {
                return Path.GetFullPath(root);
            }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
            {
                return root;
            }
        }

        /// <summary>
        /// 解析一条共享路径：绝对路径原样规范化，相对路径基于共享根目录。
        /// 与 <see cref="Core.FileSystemService.SetMounts"/> 同一套规则，
        /// 否则“页面校验通过、运行时挂载失败”会变成一对永远对不上的判断。
        /// </summary>
        public static string ResolveMountPath(ServerRuntime runtime, HfsOptions options, string? path)
            => ResolveMountPathUnder(ResolveMountRoot(runtime, options), path);

        /// <summary>
        /// 按显式给定的根目录解析共享路径（不读运行态）。
        /// 校验同时改根目录的请求时，相对挂载必须按“新的根目录”解析——按旧根校验、
        /// 重启后按新根挂载，正是两套答案对不上的根源。
        /// </summary>
        public static string ResolveMountPathUnder(string root, string? path)
        {
            var physical = (path ?? string.Empty).Trim();
            if (physical.Length == 0) return string.Empty;

            try
            {
                return Path.IsPathRooted(physical)
                    ? Path.GetFullPath(physical)
                    : Path.GetFullPath(Path.Combine(root, physical));
            }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
            {
                return physical;
            }
        }

        public static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// 规范化"对外访问域名"：允许整条链接（`https://hfs.example.com`）只取主机名，
        /// 但明确拒绝带路径或参数（悄悄丢掉 /hfs 会让分享链接指向错误位置）。
        /// 校验与保存共用这一份解析，避免"页面能存、展示却不是那个值"。
        /// </summary>
        public static bool TryNormalizePublicHost(string? raw, out string host, out string? error)
        {
            host = (raw ?? string.Empty).Trim();
            error = null;
            if (host.Length == 0) return true;

            if (host.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(host, UriKind.Absolute, out var parsedHost))
                {
                    error = "对外访问域名格式不合法（示例：hfs.example.com 或 https://hfs.example.com）";
                    return false;
                }

                if (parsedHost.AbsolutePath.Trim('/').Length > 0 || parsedHost.Query.Length > 0)
                {
                    error = "对外访问域名只填主机名，不要带路径或参数";
                    return false;
                }

                host = parsedHost.Host;
            }

            if (host.Contains('/'))
            {
                error = "对外访问域名只填主机名，不要带路径";
                return false;
            }

            if (host.Length > 0 && Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                error = "对外访问域名格式不合法（示例：hfs.example.com 或 192.168.1.10）";
                return false;
            }

            return true;
        }
    }
}
