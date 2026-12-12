using System;
using System.Threading.Tasks;
using HFS.Bootstrapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace HFS.Desktop.Services
{
    /// <summary>
    /// 内嵌 Web 服务的生命周期：装配 → 启动 → 等待 → 重启或停止。
    /// 从 <c>App</c> 里拆出来，宿主（Avalonia）只负责窗口与托盘。
    /// </summary>
    public sealed class ServerSession : IAsyncDisposable
    {
        private HfsWebHost? _host;
        private volatile bool _shuttingDown;
        private volatile bool _restartRequested;
        private volatile bool _running;

        /// <summary>宿主装配完成（尚未开始监听）。设置页在服务停止时也能显示上次的配置。</summary>
        public event Action<HfsWebHost>? Attached;

        public event Action? Started;
        public event Action<string>? Stopped;
        public event Action<string>? Log;
        public event Action<string>? Failed;

        public HfsWebHost? Host => _host;
        public bool IsRunning => _running;

        public void Start()
        {
            _shuttingDown = false;
            _ = Task.Run(LoopAsync);
        }

        /// <summary>端口 / 证书这类改动只能靠重启生效。停止主循环里的等待，让它再装配一轮。</summary>
        public void Restart()
        {
            if (_host == null) return;

            Log?.Invoke("正在重启服务…");
            _restartRequested = true;
            _ = StopCurrentAsync("正在重启…");
        }

        /// <summary>
        /// 进程退出路径：ShutdownRequested 是同步回调，这里阻塞最多 timeout 等 Web 服务收尾。
        /// </summary>
        public void StopBlocking(TimeSpan timeout)
        {
            _shuttingDown = true;
            _running = false;

            var host = _host;
            if (host == null) return;

            try
            {
                host.StopAsync(timeout).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Log?.Invoke("停止 Web 服务时出错：" + e.Message);
            }
        }

        private async Task StopCurrentAsync(string status)
        {
            var host = _host;
            if (host == null) return;

            Stopped?.Invoke(status);
            try
            {
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception e)
            {
                Log?.Invoke("重启失败：" + e.Message);
            }
        }

        private async Task LoopAsync()
        {
            while (!_shuttingDown)
            {
                var host = new HfsWebHost();
                _host = host;

                WebApplication app;
                try
                {
                    Log?.Invoke("正在初始化 Web 服务…");
                    app = host.Build(Array.Empty<string>());
                }
                catch (Exception e)
                {
                    _running = false;
                    Failed?.Invoke("Web 服务装配失败：" + e.Message);
                    return;
                }

                try
                {
                    Attached?.Invoke(host);
                    Log?.Invoke("共享目录：" + host.ResolvedRootPath);

                    await app.StartAsync();

                    _running = true;
                    Started?.Invoke();
                    Log?.Invoke("服务已启动：" + string.Join("，", host.ResolvedUrls));

                    foreach (var warning in host.StartupWarnings) Log?.Invoke("[警告] " + warning);

                    await app.WaitForShutdownAsync();
                }
                catch (Exception e)
                {
                    _running = false;
                    Failed?.Invoke("Web 服务启动失败：" + e.Message);
                    if (e.InnerException != null) Log?.Invoke("原因：" + e.InnerException.Message);
                    return;
                }
                finally
                {
                    _running = false;
                    // 释放容器：审计日志的写队列在这里刷盘，否则最后几条会随进程消失
                    await app.DisposeAsync();
                }

                if (_shuttingDown) break;

                if (_restartRequested)
                {
                    _restartRequested = false;
                    Stopped?.Invoke("正在重启…");
                    continue;
                }

                Stopped?.Invoke("已停止");
                Log?.Invoke("服务已停止。");
                break;
            }
        }

        public ValueTask DisposeAsync()
        {
            StopBlocking(TimeSpan.FromSeconds(5));
            return ValueTask.CompletedTask;
        }
    }
}
