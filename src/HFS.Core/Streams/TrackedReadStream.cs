using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Transfers;

namespace HFS.Core.Streams
{
    /// <summary>
    /// 只读包装流：统计已发送字节、并把"传输结束"这件事准确地传回调度器。
    /// <para>
    /// 为什么释放槽位必须挂在流的 Dispose 上，而不是 action 的 finally：
    /// MVC 是"action 返回之后"才开始把文件往连接里写，那时 finally 早就执行完了——
    /// 把释放放 finally 会让并发上限完全失效（现场看着像"上限不起作用"）。
    /// </para>
    /// <para>
    /// 必须完整转发 <see cref="Seek"/> / <see cref="Length"/> / <see cref="Position"/>：
    /// Range 请求依赖框架在流上定位，包装流一旦把 CanSeek 说成 false，
    /// 断点续传下载会静默退化成"每次都从头传"。
    /// </para>
    /// </summary>
    public sealed class TrackedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly TransferTicket? _ticket;
        private readonly bool _leaveOpen;
        private int _disposed;

        public TrackedReadStream(Stream inner, TransferTicket? ticket, bool leaveOpen = false)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _ticket = ticket;
            _leaveOpen = leaveOpen;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException("下载流是只读的");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("下载流是只读的");

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0) _ticket?.AddBytes(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0) _ticket?.AddBytes(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var token = Resolve(cancellationToken, out var link);
            try
            {
                var read = await _inner.ReadAsync(buffer, offset, count, token).ConfigureAwait(false);
                if (read > 0) _ticket?.AddBytes(read);
                return read;
            }
            finally
            {
                link?.Dispose();
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var token = Resolve(cancellationToken, out var link);
            try
            {
                var read = await _inner.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read > 0) _ticket?.AddBytes(read);
                return read;
            }
            finally
            {
                link?.Dispose();
            }
        }

        /// <summary>
        /// 把"框架给的令牌"和"调度器的取消令牌"合起来：桌面端点"取消"时，
        /// 正在阻塞的 ReadAsync 要能被叫醒，否则连接要等下一次写超时才断。
        /// <para>只有两侧都可取消时才建 linked CTS——每次 Read 都建一个太贵，而单侧可取消时直接用那一个即可。</para>
        /// </summary>
        private CancellationToken Resolve(CancellationToken cancellationToken, out CancellationTokenSource? link)
        {
            link = null;
            if (_ticket == null) return cancellationToken;

            var ticketToken = _ticket.Token;
            if (!ticketToken.CanBeCanceled) return cancellationToken;
            if (!cancellationToken.CanBeCanceled) return ticketToken;

            link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ticketToken);
            return link.Token;
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                if (!_leaveOpen) _inner.Dispose();
                _ticket?.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (!_leaveOpen) await _inner.DisposeAsync().ConfigureAwait(false);
                _ticket?.Dispose();
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
