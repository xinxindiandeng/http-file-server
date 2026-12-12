using System;
using System.Collections.Generic;
using System.Linq;

namespace HFS.Core.Transfers
{
    /// <summary>
    /// 按文件的下载累计（次数、字节），作为"是否值得上 P2P"的数据依据：
    /// 如果流量集中在少数热文件，P2P 有收益；如果是海量冷文件，P2P 只会增加复杂度。
    /// </summary>
    public sealed class TransferMetrics
    {
        // ponytail: 容量上限防内存无限增长；写满后淘汰最久未下载的文件。
        // 512 个文件足够反映热点分布，真需要完整历史再落库。
        private const int Capacity = 512;

        private sealed class FileStat
        {
            public long Downloads;
            public long Bytes;
            public DateTimeOffset LastSeen;
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, FileStat> _files = new(StringComparer.Ordinal);
        private long _totalDownloads;
        private long _totalBytes;

        /// <summary>一次下载结束时记账。取消/失败的传输只计实际发出的字节，不计下载次数。</summary>
        public void Record(string path, long sentBytes, bool completed)
        {
            if (string.IsNullOrEmpty(path)) return;
            var bytes = Math.Max(0, sentBytes);

            lock (_gate)
            {
                _totalBytes += bytes;
                if (completed) _totalDownloads++;

                if (!_files.TryGetValue(path, out var stat))
                {
                    if (_files.Count >= Capacity) EvictOldestLocked();
                    stat = new FileStat();
                    _files[path] = stat;
                }

                if (completed) stat.Downloads++;
                stat.Bytes += bytes;
                stat.LastSeen = DateTimeOffset.UtcNow;
            }
        }

        public TransferMetricsSnapshot Snapshot(int top = 10)
        {
            lock (_gate)
            {
                return new TransferMetricsSnapshot
                {
                    TotalDownloads = _totalDownloads,
                    TotalBytes = _totalBytes,
                    TopFiles = _files
                        .OrderByDescending(pair => pair.Value.Downloads)
                        .ThenByDescending(pair => pair.Value.Bytes)
                        .Take(Math.Max(1, top))
                        .Select(pair => new FileTransferStat
                        {
                            Path = pair.Key,
                            Downloads = pair.Value.Downloads,
                            Bytes = pair.Value.Bytes,
                            LastSeen = pair.Value.LastSeen,
                        })
                        .ToList(),
                };
            }
        }

        private void EvictOldestLocked()
        {
            var oldestKey = _files
                .OrderBy(pair => pair.Value.LastSeen)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (oldestKey != null) _files.Remove(oldestKey);
        }
    }

    /// <summary>单个文件的累计下载情况。</summary>
    public sealed class FileTransferStat
    {
        public string Path { get; set; } = string.Empty;
        public long Downloads { get; set; }
        public long Bytes { get; set; }
        public DateTimeOffset LastSeen { get; set; }
    }

    /// <summary>传输累计快照（只给管理员看）。</summary>
    public sealed class TransferMetricsSnapshot
    {
        public long TotalDownloads { get; set; }
        public long TotalBytes { get; set; }
        public IReadOnlyList<FileTransferStat> TopFiles { get; set; } = new List<FileTransferStat>();
    }
}
