using System;
using System.Collections.Generic;

namespace HFS.Core.Transfers
{
    /// <summary>一次并发申请的结局。<see cref="Queued"/> 只出现在内部流程里，对外只会是其余三种。</summary>
    public enum AcquireStatus
    {
        /// <summary>立刻拿到槽位，可以开始传输</summary>
        Started,

        /// <summary>并发已满，进队列等待（等待结果见 <see cref="DownloadScheduler.AcquireAsync"/>）</summary>
        Queued,

        /// <summary>队列已满 / 服务正在停止，直接拒绝</summary>
        Rejected,

        /// <summary>排队超时，放弃</summary>
        TimedOut,
    }

    /// <summary>
    /// 下载并发的运行时限额。全部为 0 表示"不限制"（只统计、不排队）。
    /// <para>
    /// 之所以是独立类型而不是直接读 <c>HfsOptions</c>：限额要在运行时热更新（设置页改完不重启），
    /// 而 <c>HfsOptions</c> 是启动时绑定的快照。
    /// </para>
    /// </summary>
    public sealed class TransferLimits
    {
        /// <summary>全局同时进行的下载数上限。0 = 不限。</summary>
        public int MaxConcurrent { get; set; }

        /// <summary>单个用户同时进行的下载数上限。0 = 不限。</summary>
        public int MaxPerUser { get; set; }

        /// <summary>排队长度上限（等待中的请求数）。0 = 不限。超了直接拒绝，避免雪崩式堆积。</summary>
        public int MaxQueued { get; set; }

        /// <summary>排队最长等待秒数。0 = 不限（一直等）。</summary>
        public int QueueTimeoutSeconds { get; set; }

        public bool IsUnlimited =>
            Math.Max(0, MaxConcurrent) == 0 && Math.Max(0, MaxPerUser) == 0;

        public TransferLimits Clone() => new()
        {
            MaxConcurrent = MaxConcurrent,
            MaxPerUser = MaxPerUser,
            MaxQueued = MaxQueued,
            QueueTimeoutSeconds = QueueTimeoutSeconds,
        };
    }

    /// <summary>一个正在传输的条目（对外快照，不持有任何锁）。</summary>
    public sealed class TransferEntry
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>download / upload</summary>
        public string Kind { get; set; } = "download";

        public string User { get; set; } = string.Empty;

        /// <summary>虚拟路径</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>文件总大小（字节）。未知时为 0。</summary>
        public long Size { get; set; }

        /// <summary>已发送字节</summary>
        public long Sent { get; set; }

        /// <summary>已进行毫秒数</summary>
        public double ElapsedMs { get; set; }

        /// <summary>瞬时速度（字节/秒），由采样窗口算出</summary>
        public double BytesPerSecond { get; set; }

        /// <summary>active / completed / canceled / failed</summary>
        public string State { get; set; } = "active";

        /// <summary>开始时刻（UTC）</summary>
        public DateTimeOffset StartedAt { get; set; }

        /// <summary>客户端 IP</summary>
        public string Ip { get; set; } = string.Empty;
    }

    /// <summary>一个排队中的请求（还没开始传）。</summary>
    public sealed class QueuedTransfer
    {
        public string User { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long Size { get; set; }
        public double WaitedMs { get; set; }
        public string Ip { get; set; } = string.Empty;
    }

    /// <summary>传输总览：活跃 + 排队 + 累计计数。设置页与桌面端"传输"页直接消费它。</summary>
    public sealed class TransferSnapshot
    {
        public IReadOnlyList<TransferEntry> Active { get; set; } = new List<TransferEntry>();
        public IReadOnlyList<QueuedTransfer> Waiting { get; set; } = new List<QueuedTransfer>();

        public int ActiveCount { get; set; }
        public int QueuedCount { get; set; }

        public int MaxConcurrent { get; set; }
        public int MaxPerUser { get; set; }
        public int MaxQueued { get; set; }
        public int QueueTimeoutSeconds { get; set; }

        public long Started { get; set; }
        public long Completed { get; set; }
        public long Canceled { get; set; }
        public long Failed { get; set; }
        public long Rejected { get; set; }
        public long TimedOut { get; set; }

        /// <summary>当前所有活跃下载的合计速度（字节/秒）</summary>
        public double TotalBytesPerSecond { get; set; }
    }
}
