using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HFS.Bootstrapper.Services
{
    /// <summary>DDNS 最近一次运行结果（只放内存，不持久化）。</summary>
    public sealed class DdnsState
    {
        private readonly object _gate = new();
        private bool _lastSuccess;
        private string _status = "尚未运行";
        private string _detail = string.Empty;
        private DateTimeOffset? _lastRunAt;

        public void Report(bool success, string status, string detail)
        {
            lock (_gate)
            {
                _lastSuccess = success;
                _status = status;
                _detail = detail;
                _lastRunAt = DateTimeOffset.Now;
            }
        }

        public DdnsStatus Snapshot()
        {
            lock (_gate)
            {
                return new DdnsStatus
                {
                    LastSuccess = _lastSuccess,
                    Status = _status,
                    Detail = _detail,
                    LastRunAt = _lastRunAt,
                };
            }
        }
    }

    public sealed class DdnsStatus
    {
        public bool LastSuccess { get; set; }
        public string Status { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public DateTimeOffset? LastRunAt { get; set; }
    }

    /// <summary>
    /// 定时访问服务商提供的更新地址。
    /// <para>
    /// 不探测公网 IP：No-IP / DuckDNS 这类服务商都按请求的来源 IP 判断，
    /// 用户把服务商给的完整地址填进来即可。需要显式传 IP 的服务商，
    /// 也可以把固定地址写进 URL 模板。
    /// </para>
    /// <para>
    /// 配置每轮重新读取，改设置无需重启；关闭时每 30 秒看一眼是否被打开。
    /// 日志只打印主机名，绝不打印完整 URL——里面常常带着账号和令牌。
    /// </para>
    /// </summary>
    public sealed class DdnsUpdater : BackgroundService
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

        private readonly HfsOptions _options;
        private readonly DdnsState _state;
        private readonly ILogger<DdnsUpdater> _logger;

        public DdnsUpdater(HfsOptions options, DdnsState state, ILogger<DdnsUpdater> logger)
        {
            _options = options;
            _state = state;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(30);

                try
                {
                    if (_options.DdnsEnabled)
                    {
                        if (DdnsUrl.TryNormalize(_options.DdnsUpdateUrl, out var url, out var error))
                        {
                            delay = TimeSpan.FromMinutes(Math.Clamp(_options.DdnsIntervalMinutes, 1, 1440));
                            await UpdateAsync(url, stoppingToken);
                        }
                        else
                        {
                            _state.Report(false, "配置无效", error ?? string.Empty);
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    _state.Report(false, "失败", e.Message);
                    _logger.LogWarning("DDNS 更新失败：{Message}", e.Message);
                }

                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task UpdateAsync(string url, CancellationToken cancellationToken)
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (body.Length > 200) body = body[..200];

            var host = new Uri(url).Host;
            if (response.IsSuccessStatusCode)
            {
                _state.Report(true, "成功", body);
                _logger.LogInformation("DDNS 更新成功（{Host}）：{Body}", host, body);
            }
            else
            {
                _state.Report(false, $"HTTP {(int)response.StatusCode}", body);
                _logger.LogWarning("DDNS 更新失败（{Host}）：HTTP {Status} {Body}", host, (int)response.StatusCode, body);
            }
        }
    }
}
