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
        /// <summary>当前生效的共享根目录（绝对路径）。运行期值优先于配置原文。</summary>
        public static string ResolveMountRoot(ServerRuntime runtime, HfsOptions options)
        {
            var root = runtime.RootPath;
            if (string.IsNullOrWhiteSpace(root)) root = options.RootPath;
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
        {
            var physical = (path ?? string.Empty).Trim();
            if (physical.Length == 0) return string.Empty;

            try
            {
                return Path.IsPathRooted(physical)
                    ? Path.GetFullPath(physical)
                    : Path.GetFullPath(Path.Combine(ResolveMountRoot(runtime, options), physical));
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
    }
}
