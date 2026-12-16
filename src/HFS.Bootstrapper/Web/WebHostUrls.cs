using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using HFS.Bootstrapper.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace HFS.Bootstrapper.Web
{
    /// <summary>监听地址的解析结果：URL 展示、绑定描述、HTTPS 是否真的启用。</summary>
    internal readonly record struct HostUrls(string[] Urls, string BindSummary, bool HttpsActive);

    /// <summary>把配置 / 命令行 / 显式 urls 统一解析成 Kestrel 监听。</summary>
    internal static class WebHostUrls
    {
        public static HostUrls Configure(
            WebApplicationBuilder builder, HfsOptions options, string[]? urls, X509Certificate2? certificate)
        {
            if (urls is { Length: > 0 })
            {
                builder.WebHost.UseUrls(urls);
                // 显式 urls 可能自带 https://（由 Kestrel 外围或默认证书配置兜底），
                // 状态要如实反映实际协议；没有证书时 Kestrel 会在启动时直接报错，不会静默降级
                return new HostUrls(urls, "全部接口", HasHttps(urls));
            }

            // 命令行 --urls 优先（Kestrel 默认行为）
            var fromArgs = builder.Configuration["urls"];
            if (!string.IsNullOrWhiteSpace(fromArgs))
            {
                var parsed = fromArgs.Split(';', StringSplitOptions.RemoveEmptyEntries);
                return new HostUrls(parsed, "全部接口", HasHttps(parsed));
            }

            var bindRaw = string.IsNullOrWhiteSpace(options.BindAddress) ? "*" : options.BindAddress.Trim();
            var port = options.Port is > 0 and < 65536 ? options.Port : 8080;

            // 域名在这里必须**失败**而不是回落：把 hfs.example.com 当成“所有接口”
            // 会让一个“只想绑内网卡”的配置悄悄变成全网卡开放
            if (!BindAddressParser.TryParse(bindRaw, out var bindInfo, out var bindError))
                throw new InvalidBindAddressException(bindError!);

            var http = $"http://{UrlHost(bindInfo)}:{port}";

            if (certificate == null)
            {
                builder.WebHost.UseUrls(http);
                return new HostUrls(new[] { http }, bindInfo.FamilyText, HttpsActive: false);
            }

            // 开了 HTTPS 就不能再用 UseUrls 配 HTTP：只要在 ConfigureKestrel 里显式 Listen，
            // Kestrel 就整份丢掉 UseUrls 里的地址（实测会出现“只监听 https、http 端口直接没人听”）
            //
            // HttpsOnly 时干脆不监听 HTTP：重定向方案仍要先建立一条明文连接（请求头已经裸奔过一次），
            // 只开 HTTPS 连这一步都不给。代价是首次访问必须手动敲 https://。
            var listenHttp = !options.HttpsOnly;

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                void UseTls(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen) => listen.UseHttps(certificate);

                switch (bindInfo.Kind)
                {
                    case BindKind.Any:
                        // ListenAnyIP 在双栈机器上同时接 IPv4 与 IPv6；
                        // 不能写成 Listen(IPAddress.IPv6Any)，那样部分系统上 IPv4 直接连不上
                        if (listenHttp) kestrel.ListenAnyIP(port);
                        kestrel.ListenAnyIP(options.HttpsPort, UseTls);
                        break;

                    case BindKind.Loopback:
                        if (listenHttp) kestrel.ListenLocalhost(port);
                        kestrel.ListenLocalhost(options.HttpsPort, UseTls);
                        break;

                    default:
                        var address = bindInfo.Address!;
                        if (listenHttp) kestrel.Listen(address, port);
                        kestrel.Listen(address, options.HttpsPort, UseTls);
                        break;
                }
            });

            var httpsUrl = $"https://{UrlHost(bindInfo)}:{options.HttpsPort}";

            // 优先展示 https：用户从它开始用，后续链接才不会被重定向打断
            return new HostUrls(
                listenHttp ? new[] { httpsUrl, http } : new[] { httpsUrl },
                bindInfo.FamilyText,
                HttpsActive: true);
        }

        private static bool HasHttps(string[] urls)
        {
            foreach (var url in urls)
            {
                if (url.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        /// <summary>
        /// 把监听地址渲染成 URL 里的主机部分。IPv6 必须带方括号，
        /// 否则 <c>http://::1:8080</c> 会被解析成“主机 ::1:8080”而根本不是合法 URL。
        /// </summary>
        private static string UrlHost(BindAddressInfo info)
        {
            return info.Kind switch
            {
                BindKind.Any => "*",
                BindKind.Loopback => "localhost",
                _ => info.Address!.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? "[" + info.Address + "]"
                    : info.Address!.ToString(),
            };
        }
    }
}
