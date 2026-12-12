using System;
using System.Diagnostics;
using System.Threading;

namespace HFS.Core.Transfers
{
    /// <summary>
    /// 一次下载的租约。释放即归还槽位；<see cref="AddBytes"/> 供包装流统计进度与速度。
    /// <para>
    /// 必须由响应流在 Dispose 时释放——不能只放在 action 的 finally 里：
    /// MVC 在 action 返回后才开始往连接写文件，那时 finally 已经执行过了。
    /// </para>
    /// </summary>
    public sealed class TransferTicket : IDisposable
    {
        private const double SampleWindowMs = 400;

        private readonly DownloadScheduler _owner;
        private readonly CancellationTokenSource _cts;
        private readonly long _startedTimestamp;

        private int _sent;
        private long _lastSampleTimestamp;
        private int _lastSampleSent;
        private long _speedBits;
        private int _released;
        private int _state;      // 0=active 1=completed 2=canceled 3=failed

        internal TransferTicket(DownloadScheduler owner, string user, string path, long size,
            string ip, CancellationToken requestAborted, string kind)
        {
            Kind = kind;
            _owner = owner;
            Id = Guid.NewGuid().ToString("N")[..8];
            User = user;
            Path = path;
            Size = size;
            Ip = ip;
            StartedAt = DateTimeOffset.UtcNow;
            _startedTimestamp = Stopwatch.GetTimestamp();
            _lastSampleTimestamp = _startedTimestamp;

            _cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        }

        public string Id { get; }
        public string User { get; }
        public string Path { get; }
        public long Size { get; }
        public string Ip { get; }
        public DateTimeOffset StartedAt { get; }
        public string Kind { get; }

        /// <summary>已发送字节（传输结束时用于按文件累计流量）</summary>
        public long Sent => Volatile.Read(ref _sent);

        /// <summary>传输侧要监听这个令牌：取消时让正在写的响应立刻中断。</summary>
        public CancellationToken Token => _cts.Token;

        public string State => Volatile.Read(ref _state) switch
        {
            1 => "completed",
            2 => "canceled",
            3 => "failed",
            _ => "active",
        };

        /// <summary>包装流每读出一段就调一次。速度用 400 ms 采样窗口 + EMA，避免每字节都取时间。</summary>
        public void AddBytes(int count)
        {
            if (count <= 0) return;
            Interlocked.Add(ref _sent, count);

            var now = Stopwatch.GetTimestamp();
            var lastTimestamp = Volatile.Read(ref _lastSampleTimestamp);
            var elapsedMs = (now - lastTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < SampleWindowMs) return;

            // 只有把窗口时间推进成功的那个线程才做采样：否则并发读会让同一次传输
            // 被算出好几个互相矛盾的速度（CAS 比较值若两次读取会漂移，永远比不中）
            if (Interlocked.CompareExchange(ref _lastSampleTimestamp, now, lastTimestamp) != lastTimestamp)
                return;

            var sent = Volatile.Read(ref _sent);
            var last = _lastSampleSent;      // 仅由 CAS 成功者写
            _lastSampleSent = sent;

            var instant = (sent - last) * 1000.0 / elapsedMs;
            var previous = Speed;
            var smoothed = previous <= 0 ? instant : previous * 0.6 + instant * 0.4;
            Interlocked.Exchange(ref _speedBits, BitConverter.DoubleToInt64Bits(smoothed));
        }

        public double Speed => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _speedBits));

        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void MarkFailed() => Interlocked.CompareExchange(ref _state, 3, 0);

        public void MarkCompleted() => Interlocked.CompareExchange(ref _state, 1, 0);

        public TransferEntry ToEntry()
        {
            var elapsedMs = (Stopwatch.GetTimestamp() - _startedTimestamp) * 1000.0 / Stopwatch.Frequency;
            return new TransferEntry
            {
                Id = Id,
                Kind = Kind,
                User = User,
                Path = Path,
                Size = Size,
                Sent = Volatile.Read(ref _sent),
                ElapsedMs = elapsedMs,
                BytesPerSecond = Speed,
                State = State,
                StartedAt = StartedAt,
                Ip = Ip,
            };
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;

            // 客户端中途断开（RequestAborted）时没人会调 Cancel，但状态必须记成 canceled：
            // 否则"用户关掉页面"会被统计成"下载成功"，让并发统计彻底失真
            if (_cts.IsCancellationRequested) Interlocked.CompareExchange(ref _state, 2, 0);
            else MarkCompleted();

            _owner.Release(this);
            // 不 Dispose CTS：响应流可能还持有它的 Token，Dispose 之后再读会抛
            // ObjectDisposedException，而这点泄漏（无定时器、无注册）由 GC 兜底更安全
        }
    }
}
