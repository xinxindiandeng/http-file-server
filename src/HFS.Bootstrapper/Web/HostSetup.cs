using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using HFS.Bootstrapper.Security;
using HFS.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace HFS.Bootstrapper.Web
{
    /// <summary>宿主装配期的“环境事实”：配置覆盖层、共享路径、证书。</summary>
    internal static class HostSetup
    {
        /// <summary>
        /// 把运行时设置覆盖层挂进配置系统。
        /// <para>
        /// 用 <see cref="Microsoft.Extensions.FileProviders.PhysicalFileProvider"/> 而不是直接传绝对路径：
        /// 默认文件提供程序的根是内容目录，绝对路径一旦落在根之外就会抛“path must be relative”，
        /// 而这个文件恰恰可能在别处（例如部署者把它指到 D:\hfs\settings.json）。
        /// </para>
        /// </summary>
        public static void AddSettingsOverlay(WebApplicationBuilder builder, string settingsPath)
        {
            try
            {
                var directory = Path.GetDirectoryName(settingsPath);
                if (string.IsNullOrEmpty(directory)) return;

                if (!File.Exists(settingsPath)) return;      // 没有覆盖层 = 一律按出厂配置

                builder.Configuration.AddJsonFile(
                    new Microsoft.Extensions.FileProviders.PhysicalFileProvider(directory),
                    Path.GetFileName(settingsPath),
                    optional: true,
                    reloadOnChange: false);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // 覆盖层读不了不该让服务起不来：按出厂配置跑，问题留给设置页显示
            }
        }

        /// <summary>
        /// 解析共享根目录：绝对路径原样使用，相对路径一律基于数据目录。
        /// <para>
        /// 不再“从程序目录逐级向上找”：那会让同一份配置因为输出目录层级不同而指向不同位置，
        /// 也会被源码树里遗留的 root_share 静默劫持。路径只由数据目录决定，结果可预期。
        /// </para>
        /// </summary>
        public static string ResolveSharePath(string configured)
        {
            if (Path.IsPathRooted(configured)) return Path.GetFullPath(configured);

            var resolved = Path.GetFullPath(HfsPaths.Get(configured));

            // 旧版共享目录在程序目录下；首次搬迁失败（文件被占用）时继续用旧位置，避免升级后"文件全没了"
            if (!HfsPaths.IsCustom && !Directory.Exists(resolved))
            {
                var legacy = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured));
                if (!string.Equals(legacy, resolved, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(legacy))
                {
                    return legacy;
                }
            }

            return resolved;
        }

        public static X509Certificate2? LoadCertificate(HfsOptions options, List<string> warnings)
        {
            try
            {
                var certificate = CertificateFactory.LoadOrCreate(
                    options.CertificatePath, options.CertificatePassword, warnings.Add);

                if (options.HttpsPort is <= 0 or > 65535)
                {
                    warnings.Add($"HttpsPort={options.HttpsPort} 非法，HTTPS 未启动。");
                    return null;
                }

                return certificate;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                warnings.Add($"HTTPS 证书装配失败，已回落到纯 HTTP：{e.Message}");
                return null;
            }
        }

        /// <summary>把证书事实写进运行期状态，设置页只读它，不自己推断。</summary>
        public static void FillCertificateFacts(ServerRuntime runtime, X509Certificate2 certificate)
        {
            runtime.CertificateSubject = certificate.Subject;
            runtime.CertificateIssuer = certificate.Issuer;
            runtime.CertificateNotAfter = certificate.NotAfter.ToUniversalTime();
            runtime.CertificateThumbprint = certificate.Thumbprint;
            runtime.CertificateSelfSigned = string.Equals(
                certificate.Subject, certificate.Issuer, StringComparison.OrdinalIgnoreCase);
        }
    }
}
