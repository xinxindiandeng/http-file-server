using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 审计日志：把"谁在什么时候对哪个路径做了什么、结果如何"落成一行 JSON。
    /// <para>
    /// 为什么单独一份而不是写进框架日志：文件服务器最常被问的问题是"这个文件谁删的"。
    /// 框架日志混着请求流水、告警、堆栈，且默认不落盘；审计要的是可 grep、可留档、
    /// 不因日志级别调整而消失。所以它有自己的文件、自己的开关。
    /// </para>
    /// <para>
    /// 写盘走后台队列：审计不能拖慢请求，也不能因为磁盘慢就让上传卡住。
    /// 队列满时丢弃并记一条警告——宁可少一条审计，也不能把服务拖死。
    /// </para>
    /// </summary>
    public sealed class AuditLog : IAsyncDisposable
    {
        private readonly HfsOptions _options;
        private readonly string _directory;
        private readonly Channel<string> _channel;
        private readonly Task _writer;
        private readonly CancellationTokenSource _cts = new();
        private readonly Action<string>? _warn;

        public AuditLog(HfsOptions options, string directory, Action<string>? warn = null)
        {
            _options = options;
            _directory = directory;
            _warn = warn;

            _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4096)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true
            });

            _writer = Task.Run(WriteLoopAsync);
        }

        /// <summary>审计文件所在目录（设置页展示用）</summary>
        public string Directory => _directory;

        /// <summary>
        /// 记录一条审计。任何字段都可为空——审计本身绝不能抛异常打断业务。
        /// </summary>
        /// <param name="action">动作标识：login.success / login.fail / upload / delete / settings.change …</param>
        /// <param name="user">账号名（匿名记 anonymous）</param>
        /// <param name="ip">来源 IP</param>
        /// <param name="path">涉及的虚拟路径</param>
        /// <param name="result">ok / denied / error</param>
        /// <param name="detail">补充说明（失败原因、改动摘要等）</param>
        public void Write(string action, string? user, string? ip, string? path = null,
            string result = "ok", string? detail = null)
        {
            if (!_options.AuditEnabled) return;

            try
            {
                var line = JsonSerializer.Serialize(new
                {
                    ts = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                    action,
                    user = string.IsNullOrWhiteSpace(user) ? "anonymous" : user,
                    ip = ip ?? "-",
                    path,
                    result,
                    detail
                });

                // TryWrite 而不是 WriteAsync：调用点在请求线程上，不能等磁盘
                if (!_channel.Writer.TryWrite(line))
                    _warn?.Invoke("审计队列已满，本批事件被丢弃（磁盘可能过慢）。");
            }
            catch (Exception)
            {
                // 审计失败不影响业务
            }
        }

        private async Task WriteLoopAsync()
        {
            var buffer = new StringBuilder(256);
            StreamWriter? writer = null;
            DateOnly currentDay = default;

            try
            {
                await foreach (var line in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    var today = DateOnly.FromDateTime(DateTime.Now);
                    if (writer == null || today != currentDay)
                    {
                        if (writer != null) await writer.DisposeAsync().ConfigureAwait(false);

                        System.IO.Directory.CreateDirectory(_directory);
                        currentDay = today;

                        var file = Path.Combine(_directory, $"audit-{today:yyyyMMdd}.log");
                        var stream = new FileStream(
                            file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite,
                            bufferSize: 8192, options: FileOptions.Asynchronous);
                        writer = new StreamWriter(stream, new UTF8Encoding(false));
                    }

                    buffer.Clear();
                    buffer.Append(line).Append('\n');
                    await writer.WriteAsync(buffer.ToString().AsMemory()).ConfigureAwait(false);

                    // 队列暂时排空就立即刷盘：审计的价值在于进程被强杀后还能看到最后几条
                    if (_channel.Reader.Count == 0)
                        await writer.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _warn?.Invoke("审计日志写入失败，后续事件不再记录：" + e.Message);
            }
            finally
            {
                if (writer != null)
                {
                    try { await writer.FlushAsync().ConfigureAwait(false); } catch (Exception) { /* 停止期忽略 */ }
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();

            try
            {
                await _writer.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 磁盘太慢：不再等，让进程退出
            }
            finally
            {
                _cts.Cancel();
                _cts.Dispose();
            }
        }
    }
}
