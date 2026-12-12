using System.Net;
using System.Net.Sockets;
using HFS.Bootstrapper;
using Microsoft.AspNetCore.Builder;

namespace HFS.Portability;

/// <summary>
/// 进程内起一个**真实**的 HFS 服务端（真的 Kestrel、真的端口、真的文件系统）。
/// <para>
/// 不用 TestServer 的原因：TestServer 走内存管道，绕开了监听、TLS、Range 响应头这些
/// 真正会因平台而变的东西——而"跨平台是否一致"恰恰问的就是这些。
/// </para>
/// <para>
/// 用<b>进程内</b>而不是起子进程的原因：CI 上子进程的 stdout/stderr 与退出码在三个平台
/// 表现不一（Windows 的进程树、macOS 的信号），一旦服务端起不来，排查成本会盖过收益。
/// </para>
/// </summary>
internal sealed class ServerHarness : IAsyncDisposable
{
    private const string AdminName = "probe-admin";
    private const string AdminSecret = "probe-secret-123";

    private readonly HfsWebHost _host;
    private readonly WebApplication _app;

    private ServerHarness(
        HfsWebHost host, WebApplication app, HttpClient client, string baseUrl, string shareDir, string dataDir)
    {
        _host = host;
        _app = app;
        Client = client;
        BaseUrl = baseUrl;
        ShareDirectory = shareDir;
        DataDirectory = dataDir;
    }

    public HttpClient Client { get; }
    public string BaseUrl { get; }
    public string ShareDirectory { get; }
    public string DataDirectory { get; }

    public string AdminUser => AdminName;
    public string AdminPassword => AdminSecret;

    public bool HttpsActive => _host.HttpsActive;
    public string[] Urls => _host.ResolvedUrls;
    public IReadOnlyList<string> Warnings => _host.StartupWarnings;
    public IReadOnlyList<string> Accounts => _host.AccountSummary;

    /// <summary>
    /// 启动服务端。<paramref name="https"/> 为 true 时不传显式 urls——
    /// 只有走"配置驱动"的分支才会装配证书与 TLS 监听（显式 urls 会绕过 https 端点）。
    /// </summary>
    public static async Task<ServerHarness> StartAsync(
        bool https, string workDir, string shareDir, string dataDir)
    {
        // HfsPaths 的静态构造只跑一次，数据目录必须在这里定下来
        Environment.SetEnvironmentVariable("HFS_DATA_DIR", dataDir);
        Environment.SetEnvironmentVariable("HFS_Hfs__RootPath", shareDir);
        Environment.SetEnvironmentVariable("HFS_Hfs__BindAddress", "127.0.0.1");
        Environment.SetEnvironmentVariable("HFS_Hfs__HttpsEnabled", https ? "true" : "false");
        Environment.SetEnvironmentVariable("HFS_Hfs__HttpsOnly", "false");
        Environment.SetEnvironmentVariable("HFS_Hfs__SettingsFile", Path.Combine(workDir, "hfs-settings.json"));
        Environment.SetEnvironmentVariable("HFS_Hfs__AdminUser__Username", AdminName);
        Environment.SetEnvironmentVariable("HFS_Hfs__AdminUser__Password", AdminSecret);
        // 探针自己就是压测器：限流/锁定开着只会让断言变成"偶发失败"
        Environment.SetEnvironmentVariable("HFS_Hfs__RateLimitPerMinute", "0");
        Environment.SetEnvironmentVariable("HFS_Hfs__LoginAttemptsPerFiveMinutes", "500");
        Environment.SetEnvironmentVariable("HFS_Hfs__MaxDownloadSpeed", "0");
        Environment.SetEnvironmentVariable("HFS_Hfs__MaxUploadSpeed", "0");

        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var httpPort = FreePort();
            var httpsPort = FreePort();

            Environment.SetEnvironmentVariable("HFS_Hfs__Port", httpPort.ToString());
            Environment.SetEnvironmentVariable("HFS_Hfs__HttpsPort", httpsPort.ToString());

            var host = new HfsWebHost();
            WebApplication? app = null;
            try
            {
                app = host.Build(
                    Array.Empty<string>(),
                    // https 模式必须留空 urls：显式 urls 会让 WebHostUrls 直接 UseUrls，
                    // 证书根本不参与装配，测出来的是"HTTP 能用"，而不是"TLS 能用"
                    https ? null : new[] { $"http://127.0.0.1:{httpPort}" });

                await app.StartAsync();

                var baseUrl = https ? $"https://127.0.0.1:{httpsPort}" : $"http://127.0.0.1:{httpPort}";

                var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) };
                // 自签名证书是设计的一部分（首次启动自动生成），探针当然要接受它
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

                return new ServerHarness(
                    host, app,
                    // BaseAddress 定下来，断言里就能写相对路径；中文文件名由 HttpClient 自己转义
                    new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120), BaseAddress = new Uri(baseUrl + "/") },
                    baseUrl, shareDir, dataDir);
            }
            catch (Exception e) when (IsPortRace(e))
            {
                // 挑端口到真正绑定之间被别人抢走：换端口重来。这种噪声不该变红
                last = e;
                if (app != null) await SafeDisposeAsync(app);
            }
        }

        throw new InvalidOperationException("服务端启动失败：" + last?.Message, last);
    }

    private static bool IsPortRace(Exception e) =>
        e is IOException or SocketException
        || (e.InnerException != null && IsPortRace(e.InnerException));

    private static async Task SafeDisposeAsync(WebApplication app)
    {
        try { await app.DisposeAsync(); }
        catch { /* 启动失败后的清理，失败无所谓 */ }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.StopAsync(TimeSpan.FromSeconds(10));
        await _app.DisposeAsync();
    }
}
