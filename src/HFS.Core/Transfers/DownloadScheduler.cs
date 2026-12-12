using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HFS.Core.Transfers
{
    /// <summary>
    /// 下载并发调度器：全局上限 + 每用户上限 + 有界队列 + 排队超时。
    /// <para>
    /// 为什么需要它：Kestrel 默认对请求一视同仁，N 个人同时拖大文件就变成 N 条全速流，
    /// 磁盘寻道被彻底打散，所有人都慢；而一旦有人开 20 个连接，其他人基本没得用。
    /// 光靠"限速"解决不了这个——限速管的是**单条**连接，管不了**条数**。
    /// </para>
    /// <para>
    /// 与参考实现（demo 里的 SmartThreadPool + MaxConnections）的两处关键差别：
    /// ① 超限**排队**而不是直接关连接——关连接会让浏览器报"下载失败"，而排队只是慢一点，
    ///   而且客户端能从 <c>Retry-After</c> 知道该等多久；
    /// ② 唤醒是 work-conserving 的：队头用户配额满了就跳过它先放行后面的人，
    ///   否则一个用户开满自己的配额就能把整条队列堵死（多用户场景下这是致命的）。
    /// </para>
    /// </summary>
    public class DownloadScheduler : IDisposable
    {
        private sealed class Slot
        {
            public required string User { get; init; }
            public required string Path { get; init; }
            public required long Size { get; init; }
            public required string Ip { get; init; }
            public required CancellationToken RequestAborted { get; init; }
            public required TaskCompletionSource<TransferTicket?> Completion { get; init; }
            public required long EnqueuedTimestamp { get; init; }

            /// <summary>在队列链表里的节点，超时/取消时靠它精确摘除</summary>
            public LinkedListNode<Slot>? Node { get; set; }
        }

        private readonly object _gate = new();
        private readonly LinkedList<Slot> _queue = new();
        private readonly ConcurrentDictionary<string, TransferTicket> _active = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _perUser = new(StringComparer.OrdinalIgnoreCase);

        private TransferLimits _limits = new();
        private int _activeCount;
        private bool _disposed;

        private long _started;
        private long _completed;
        private long _canceled;
        private long _failed;
        private long _rejected;
        private long _timedOut;

        public TransferLimits Limits
        {
            get { lock (_gate) return _limits.Clone(); }
        }

        /// <summary>当前活跃数（轻量，供拒绝路径拼错误体——那里不能构造完整快照）</summary>
        public int ActiveCount
        {
            get { lock (_gate) return _activeCount; }
        }

        /// <summary>当前排队数（同上）</summary>
        public int QueuedCount
        {
            get { lock (_gate) return _queue.Count; }
        }

        /// <summary>按文件的累计传输数据（管理员可观测面板；也是日后决定是否上 P2P 的依据）</summary>
        public TransferMetrics Metrics { get; } = new();

        /// <summary>票的方向标签。上传调度器覆写为 upload，监控据此区分方向。</summary>
        internal virtual string TicketKind => "download";

        /// <summary>热更新限额。收紧时不会踢掉已经在传的任务，只影响后续放行。</summary>
        public void UpdateLimits(TransferLimits limits)
        {
            lock (_gate)
            {
                _limits = limits?.Clone() ?? new TransferLimits();
                // 放宽限额后可能有排队的人能立刻开始
                PumpLocked();
            }
        }

        /// <summary>
        /// 申请一个下载槽位。返回 Started 时调用方**必须**把 ticket 交给响应流并在结束时释放；
        /// 其余状态表示没有拿到槽位，调用方应回 503（带 Retry-After）或 429。
        /// </summary>
        public async Task<(AcquireStatus Status, TransferTicket? Ticket, int RetryAfterSeconds)> AcquireAsync(
            string user, string path, long size, string ip, CancellationToken requestAborted)
        {
            Slot? pending = null;
            int retryAfter = 5;

            lock (_gate)
            {
                if (_disposed)
                    return (AcquireStatus.Rejected, null, 5);

                if (CanStartLocked(user))
                    return (AcquireStatus.Started, StartLocked(user, path, size, ip, requestAborted), 0);

                if (_limits.MaxQueued > 0 && _queue.Count >= _limits.MaxQueued)
                {
                    _rejected++;
                    // 队列满时给一个保守的等待建议：按当前活跃数估一轮的时长没有意义，
                    // 直接给固定值，让客户端退避重试比"精确预测"更可靠
                    return (AcquireStatus.Rejected, null, 5);
                }

                pending = new Slot
                {
                    User = user,
                    Path = path,
                    Size = size,
                    Ip = ip,
                    RequestAborted = requestAborted,
                    Completion = new TaskCompletionSource<TransferTicket?>(
                        TaskCreationOptions.RunContinuationsAsynchronously),
                    EnqueuedTimestamp = Stopwatch.GetTimestamp(),
                };
                pending.Node = _queue.AddLast(pending);
                retryAfter = _limits.QueueTimeoutSeconds > 0 ? _limits.QueueTimeoutSeconds : 5;
            }

            // 排队：等"被放行"或"超时"或"客户端断开"
            var timeout = _limits.QueueTimeoutSeconds > 0
                ? Task.Delay(TimeSpan.FromSeconds(_limits.QueueTimeoutSeconds), requestAborted)
                : Task.Delay(Timeout.Infinite, requestAborted);

            var finished = await Task.WhenAny(pending.Completion.Task, timeout).ConfigureAwait(false);
            if (finished == pending.Completion.Task)
            {
                var ticket = await pending.Completion.Task.ConfigureAwait(false);
                return ticket == null
                    ? (AcquireStatus.Rejected, null, 5)
                    : (AcquireStatus.Started, ticket, 0);
            }

            // 超时 / 客户端断开：必须把占位摘掉，否则队列里会留一个永远等不到的幽灵
            lock (_gate)
            {
                if (pending.Node?.List != null)
                {
                    _queue.Remove(pending.Node);
                    pending.Node = null;
                    if (!requestAborted.IsCancellationRequested) _timedOut++;
                    return (AcquireStatus.TimedOut, null, retryAfter);
                }
            }

            // 摘除失败说明它在同一瞬间被放行了，票已经发出，照常开始
            var late = await pending.Completion.Task.ConfigureAwait(false);
            return late == null
                ? (AcquireStatus.Rejected, null, 5)
                : (AcquireStatus.Started, late, 0);
        }

        private bool CanStartLocked(string user)
        {
            if (_limits.MaxConcurrent > 0 && _activeCount >= _limits.MaxConcurrent) return false;
            if (_limits.MaxPerUser > 0
                && _perUser.TryGetValue(user, out var used)
                && used >= _limits.MaxPerUser)
            {
                return false;
            }
            return true;
        }

        private TransferTicket StartLocked(string user, string path, long size, string ip, CancellationToken requestAborted)
        {
            var ticket = new TransferTicket(this, user, path, size, ip, requestAborted, TicketKind);
            _active[ticket.Id] = ticket;
            _activeCount++;
            _perUser[user] = _perUser.TryGetValue(user, out var used) ? used + 1 : 1;
            _started++;
            return ticket;
        }

        /// <summary>
        /// 按 FIFO 顺序尽量放行。遇到"该用户配额已满"的就跳过并继续往后看——
        /// 这一条是多用户公平性的关键：否则排在最前面的重用户会把整条队列锁死。
        /// </summary>
        private void PumpLocked()
        {
            if (_disposed || _queue.Count == 0) return;

            var node = _queue.First;
            while (node != null)
            {
                var next = node.Next;
                if (CanStartLocked(node.Value.User))
                {
                    _queue.Remove(node);
                    node.Value.Node = null;
                    var ticket = StartLocked(node.Value.User, node.Value.Path, node.Value.Size,
                        node.Value.Ip, node.Value.RequestAborted);
                    node.Value.Completion.TrySetResult(ticket);
                }
                node = next;
            }
        }

        internal void Release(TransferTicket ticket)
        {
            lock (_gate)
            {
                if (!_active.TryRemove(ticket.Id, out _)) return;   // 幂等
                _activeCount--;
                if (_perUser.TryGetValue(ticket.User, out var used))
                {
                    if (used <= 1) _perUser.Remove(ticket.User);
                    else _perUser[ticket.User] = used - 1;
                }

                var state = ticket.State;
                switch (state)
                {
                    case "canceled": _canceled++; break;
                    case "failed": _failed++; break;
                    default: _completed++; break;
                }

                // 取消/失败也计入字节（它们确实占用了带宽），但下载次数只算完整传完的
                Metrics.Record(ticket.Path, ticket.Sent, state == "completed");

                PumpLocked();
            }
        }

        /// <summary>按 id 取一个正在进行中的传输（请求方据此判断归属与权限）</summary>
        public TransferTicket? Find(string id) =>
            !string.IsNullOrEmpty(id) && _active.TryGetValue(id, out var ticket) ? ticket : null;

        /// <summary>按 id 取消一个正在进行的下载（桌面端"取消"按钮走这里）。</summary>
        public bool TryCancel(string id)
        {
            if (!_active.TryGetValue(id, out var ticket)) return false;
            ticket.Cancel();
            return true;
        }

        /// <summary>取消某个用户的全部下载（改口令 / 禁用账号时用）。</summary>
        public int CancelAllFor(string user)
        {
            var count = 0;
            foreach (var ticket in _active.Values)
            {
                if (!string.Equals(ticket.User, user, StringComparison.OrdinalIgnoreCase)) continue;
                ticket.Cancel();
                count++;
            }
            return count;
        }

        public TransferSnapshot Snapshot()
        {
            List<QueuedTransfer> waiting;
            int queued;
            int activeCount;
            TransferLimits limits;

            lock (_gate)
            {
                limits = _limits.Clone();
                activeCount = _activeCount;
                queued = _queue.Count;
                var now = Stopwatch.GetTimestamp();
                waiting = _queue
                    .Select(slot => new QueuedTransfer
                    {
                        User = slot.User,
                        Path = slot.Path,
                        Size = slot.Size,
                        Ip = slot.Ip,
                        WaitedMs = (now - slot.EnqueuedTimestamp) * 1000.0 / Stopwatch.Frequency,
                    })
                    .ToList();
            }

            // 快照读取放在锁外：Ticket 自身的计数是无锁的，锁内只做"把队列抄一份"
            var active = _active.Values.Select(t => t.ToEntry()).ToList();

            return new TransferSnapshot
            {
                Active = active,
                Waiting = waiting,
                ActiveCount = activeCount,
                QueuedCount = queued,
                MaxConcurrent = limits.MaxConcurrent,
                MaxPerUser = limits.MaxPerUser,
                MaxQueued = limits.MaxQueued,
                QueueTimeoutSeconds = limits.QueueTimeoutSeconds,
                Started = Interlocked.Read(ref _started),
                Completed = Interlocked.Read(ref _completed),
                Canceled = Interlocked.Read(ref _canceled),
                Failed = Interlocked.Read(ref _failed),
                Rejected = Interlocked.Read(ref _rejected),
                TimedOut = Interlocked.Read(ref _timedOut),
                TotalBytesPerSecond = active.Sum(t => t.BytesPerSecond),
            };
        }

        public void Dispose()
        {
            List<Slot> pending;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                pending = _queue.ToList();
                _queue.Clear();
            }

            // 排队中的人不会有人再来放行它们，必须显式叫醒（否则请求会挂到超时）
            foreach (var slot in pending) slot.Completion.TrySetResult(null);
        }
    }
}
