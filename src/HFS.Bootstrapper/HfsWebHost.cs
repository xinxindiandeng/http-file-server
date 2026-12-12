using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Plugins;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Settings;
using HFS.Bootstrapper.Web;
using HFS.Core;
using HFS.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HFS.Bootstrapper
{
    /// <summary>
    /// HFS Web 主机管理器（门面）。
    /// 装配细节拆到 <see cref="HostSetup"/>、<see cref="WebHostUrls"/>、<see cref="WebHostServices"/>、
    /// <see cref="WebHostPipeline"/>；宿主（Console / Avalonia）只调用 Build + RunAsync + StopAsync。
    /// </summary>
    public class HfsWebHost
    {
        /// <summary>登录限流策略名，供 [EnableRateLimiting] 引用</summary>
        public const string LoginRateLimitPolicy = "login";

        private WebApplication? _app;

        /// <summary>插件宿主。没启用插件时为 null，调用方只需判空即可。</summary>
        private PluginHost? _pluginHost;

        /// <summary>已发现的插件（启动清单与 /api/system/plugins 共用同一份事实）</summary>
        public IReadOnlyList<PluginInfo> PluginSummary => _pluginHost?.Plugins ?? Array.Empty<PluginInfo>();

        /// <summary>装配期填好的运行期事实，设置页只读它，不自己推断</summary>
        private ServerRuntime _runtime = new();

        /// <summary>解析后的共享根目录物理路径（诊断用）</summary>
        public string ResolvedRootPath { get; private set; } = string.Empty;

        /// <summary>实际监听地址列表</summary>
        public string[] ResolvedUrls { get; private set; } = Array.Empty<string>();

        /// <summary>监听地址的人类可读描述（全部接口 / 仅本机 / IPv4 / IPv6）</summary>
        public string BindSummary { get; private set; } = "全部接口";

        /// <summary>
        /// 对外访问地址：配了 PublicHost 就用域名替换主机部分，否则等同 ResolvedUrls。
        /// 只用于展示与分享链接——它不改变任何实际监听，服务端也无法替你把域名解析过来。
        /// </summary>
        public string[] PublicUrls { get; private set; } = Array.Empty<string>();

        /// <summary>HTTPS 是否真的启用了（证书装配成功且端口有效）</summary>
        public bool HttpsActive { get; private set; }

        /// <summary>
        /// 给用户看的地址：通配地址（* / +）浏览器打不开，换成本机回环。
        /// 宿主不再各自实现一遍这个替换——两份实现迟早会漂移。
        /// </summary>
        public string DisplayUrl => ResolvedUrls.Length == 0
            ? "http://localhost:8080"
            : ResolvedUrls[0].Replace("://*", "://localhost").Replace("://+", "://localhost");

        /// <summary>启动期收集的配置告警，宿主可显示到自己的日志窗口</summary>
        public List<string> StartupWarnings { get; } = new();

        /// <summary>版本号（程序集信息版本）。桌面端标题与设置页共用它，不再各自读一次。</summary>
        public string Version { get; } = typeof(HfsWebHost).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "dev";

        /// <summary>
        /// 已装配的配置实例。宿主（桌面客户端）用它读取当前生效值，
        /// 而不是再建一个 ConfigurationBuilder 解析同一份文件——两套解析早晚会给出两个答案。
        /// </summary>
        public HfsOptions? Options { get; private set; }

        /// <summary>
        /// 已构建的服务容器。<see cref="Build"/> 之后可用，桌面端通过它拿 SettingsService，
        /// 与网页端共用同一套校验/落盘/审计逻辑（而不是在客户端里再写一遍）。
        /// </summary>
        public IServiceProvider? Services => _app?.Services;

        /// <summary>
        /// 已加载的账号与规则数（不含口令）。
        /// 多账号最容易踩的坑是“配置写进文件了，但环境变量/节名不对，规则一条都没绑上”——
        /// 那种情况下登录仍成功，只是什么都干不了。把结果打印出来，一眼就能看见。
        /// </summary>
        public IReadOnlyList<string> AccountSummary { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// 把监听地址换成对外域名（配了 PublicHost 才有意义）。
        /// <para>
        /// 静态且对外：设置保存时要用同一套规则立刻重算，不能自己再写一份——
        /// 两份实现迟早不一致，表现就是“概览显示新域名、分享链接还是旧 IP”。
        /// </para>
        /// </summary>
        public static string[] ApplyPublicHost(string[] urls, string? publicHost)
        {
            if (string.IsNullOrWhiteSpace(publicHost)) return urls;

            var host = publicHost.Trim();
            // 允许用户连协议一起填（https://hfs.example.com），只取主机名部分
            if (host.Contains("://", StringComparison.Ordinal))
            {
                if (Uri.TryCreate(host, UriKind.Absolute, out var parsed)) host = parsed.Host;
            }

            var result = new string[urls.Length];
            for (var i = 0; i < urls.Length; i++)
            {
                if (Uri.TryCreate(urls[i], UriKind.Absolute, out var uri))
                {
                    var builder = new UriBuilder(uri) { Host = host };
                    result[i] = builder.Uri.ToString().TrimEnd('/');
                    continue;
                }

                // 通配主机（http://*:8080）不是合法 URI，TryCreate 必然失败——
                // 而这恰好是最常见的情形（默认绑所有接口）。按 scheme://host:port 的形状手工替换，
                // 保端口、保协议，只换主机段
                var schemeEnd = urls[i].IndexOf("://", StringComparison.Ordinal);
                if (schemeEnd > 0)
                {
                    var scheme = urls[i][..schemeEnd];
                    var rest = urls[i][(schemeEnd + 3)..];
                    var colon = rest.LastIndexOf(':');
                    var port = colon >= 0 ? rest[colon..] : string.Empty;
                    result[i] = scheme + "://" + host + port;
                    continue;
                }

                result[i] = urls[i];
            }

            return result;
        }

        /// <summary>
        /// 构建 Web 应用。
        /// </summary>
        /// <param name="args">命令行参数</param>
        /// <param name="urls">
        /// 显式监听地址。传 null 表示按配置的 BindAddress/Port 自动决定
        /// （这样端口只有一个来源，不会出现“appsettings 写 8080、代码写死 8080”的分裂）。
        /// </param>
        public WebApplication Build(string[] args, string[]? urls = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = AppContext.BaseDirectory
            });

            // 让环境变量可以覆盖配置（Hfs__Port=9000），容器/服务部署必需。
            // 覆盖层 hfs-settings.json 加在 appsettings.json 之后、环境变量之前：
            // 界面里改的东西能覆盖出厂配置，而部署者的环境变量仍然最高优先级。
            //
            // 但“覆盖层自己在哪”必须先知道，而此时环境变量还没进配置系统（进了就会排到覆盖层后面，
            // 那就变成“设置文件能覆盖环境变量”，与上面的优先级相反）。所以这一个键单独从环境变量读一次。
            var settingsPath = SettingsStore.ResolvePath(
                Environment.GetEnvironmentVariable("HFS_Hfs__SettingsFile")
                ?? builder.Configuration["Hfs:SettingsFile"]);

            HostSetup.AddSettingsOverlay(builder, settingsPath);

            builder.Configuration.AddEnvironmentVariables("HFS_");

            // ExceptionHandlerMiddleware 会为同一个异常再记一条 Error（“An unhandled exception has occurred…”），
            // 与管道里的记录完全重复——同一条异常出现两次，读日志的人会以为出了两个问题。
            // 我们的记录带 Method/Path/状态，是框架那条的超集，所以把这份重复的降掉。
            builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.Critical);

            var options = builder.Configuration.GetSection(HfsOptions.SectionName).Get<HfsOptions>() ?? new HfsOptions();
            ResolvedRootPath = HostSetup.ResolveSharePath(options.RootPath);
            options.RootPath = ResolvedRootPath;
            Options = options;

            var certificate = options.HttpsEnabled ? HostSetup.LoadCertificate(options, StartupWarnings) : null;
            HttpsActive = certificate != null;

            // 只开 HTTPS 却没有证书，等于什么都不开——这是配置错误，必须说清楚
            if (options.HttpsOnly && certificate == null)
                StartupWarnings.Add("已设置只监听 HTTPS，但证书装配失败，已回落到 HTTP。请检查证书文件与口令。");

            _runtime = new ServerRuntime
            {
                RootPath = ResolvedRootPath,
                BaseDirectory = HfsPaths.DataDirectory,
                SettingsFile = settingsPath,
                AuditDirectory = HfsPaths.Get("logs"),
                HttpsActive = HttpsActive,
                CertificatePath = options.CertificatePath
            };

            if (certificate != null) HostSetup.FillCertificateFacts(_runtime, certificate);

            var accounts = WebHostServices.Configure(builder, options, certificate, _runtime, StartupWarnings);
            AccountSummary = accounts.Describe();

            // 插件必须在 Build 之前注册服务、Build 之后挂中间件。
            // 加载失败只记告警：插件是外部产物，不该让整个服务起不来。
            _pluginHost = new PluginHost(options, StartupWarnings.Add);
            _pluginHost.Load();
            _pluginHost.ConfigureServices(builder.Services);
            builder.Services.AddSingleton(_pluginHost);

            var hostUrls = WebHostUrls.Configure(builder, options, urls, certificate);
            ResolvedUrls = hostUrls.Urls;
            BindSummary = hostUrls.BindSummary;
            HttpsActive = hostUrls.HttpsActive;

            PublicUrls = ApplyPublicHost(ResolvedUrls, options.PublicHost);

            _runtime.Urls = ResolvedUrls;
            _runtime.PublicUrls = PublicUrls;
            _runtime.BindSummary = BindSummary;
            _runtime.HttpsActive = HttpsActive;
            _runtime.ClearPendingRestart();

            _app = builder.Build();
            WebHostPipeline.Configure(_app, options, _runtime, HttpsActive, StartupWarnings, _pluginHost);

            return _app;
        }

        /// <summary>
        /// 优雅停止：让进行中的下载有机会收尾。
        /// 原实现是 TODO 空方法，桌面端关闭窗口时只能靠进程被强杀。
        /// </summary>
        public async Task StopAsync(TimeSpan? timeout = null)
        {
            if (_app == null) return;
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            try
            {
                await _app.StopAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 超时后放弃等待
            }
        }
    }
}
