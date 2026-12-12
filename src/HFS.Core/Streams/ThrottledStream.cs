using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace HFS.Core.Streams
{
    /// <summary>
    /// 限速流：读得比配额快就等一等。
    /// <para>
    /// 用"累计字节 vs 应耗时"的水位差做单点节流，而不是令牌桶：
    /// 令牌桶要维护桶容量、补充速率、并发锁，而这里只有一个读者（一条 HTTP 连接），
    /// 水位差就够精确，且不会有桶容量带来的突发抖动。
    /// </para>
    /// <para>
    /// 支持 Seek：框架处理 Range 请求时会定位到区间起点。定位后必须把基准点也重置，
    /// 否则从文件尾部拖动进度条会被"前面已经限过的速"继续惩罚几秒。
    /// </para>
    /// </summary>
    public sealed class ThrottledStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _bytesPerSecond;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private long _served;
        private long _baselineMs;

        /// <param name="inner">被包装的流</param>
        /// <param name="bytesPerSecond">每秒允许的字节数；0 或负数表示不限速（此时应直接用原流）</param>
        public ThrottledStream(Stream inner, long bytesPerSecond)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _bytesPerSecond = bytesPerSecond;
        }

        /// <summary>0 表示不限速。调用方据此决定要不要包装，避免白白多一层虚调用。</summary>
        public static Stream Wrap(Stream inner, long bytesPerSecond)
            => bytesPerSecond > 0 ? new ThrottledStream(inner, bytesPerSecond) : inner;

        private async ValueTask ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            if (_bytesPerSecond <= 0 || bytes <= 0) return;

            _served += bytes;

            var targetMs = _served * 1000.0 / _bytesPerSecond;
            var actualMs = _clock.Elapsed.TotalMilliseconds - _baselineMs;
            var wait = targetMs - actualMs;

            // 小于 5ms 的等待不值得上下文切换；攒到下一个数据块再等。
            // 代价是限速点最多晚 5ms，用户感知不到；换来中速限流时 timer 数减半以上。
            if (wait < 5) return;

            await Task.Delay(TimeSpan.FromMilliseconds(wait), cancellationToken).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- 读

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            ThrottleAsync(n, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            await ThrottleAsync(n, cancellationToken).ConfigureAwait(false);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            await ThrottleAsync(n, cancellationToken).ConfigureAwait(false);
            return n;
        }

        // ---------------------------------------------------------------- 写（上传限速用）

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrottleAsync(count, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            _inner.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await ThrottleAsync(count, cancellationToken).ConfigureAwait(false);
            await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await ThrottleAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- 位置与元数据

        public override bool CanRead => _inner.CanRead;
        public override bool CanWrite => _inner.CanWrite;
        public override bool CanSeek => _inner.CanSeek;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var position = _inner.Seek(offset, origin);

            // 基准点跟着走：限速是"单位时间的数据量"，跨越位置之后旧账不该继续算
            _served = 0;
            _baselineMs = (long)_clock.Elapsed.TotalMilliseconds;
            return position;
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override void SetLength(long value) => _inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
