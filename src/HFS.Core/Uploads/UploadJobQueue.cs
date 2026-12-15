using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;

namespace HFS.Core.Uploads
{
    /// <summary>
    /// 上传收尾任务队列。
    /// <para>
    /// 为什么要有它：分片传完之后的"读全文件头尾算指纹、写内容索引"是纯 IO 工作，
    /// 放在 complete 请求里会让大文件上传的最后一秒变成"转圈等哈希"，
    /// 并发上传时还会把磁盘占满、拖慢正在传的分片。
    /// 这里改成 complete 只做零拷贝改名 + 投递任务，后台单消费者按顺序算。
    /// </para>
    /// <para>
    /// 内存队列而非外部 MQ：进程内没有第二个消费者，也不值得为它引入一个中间件。
    /// ponytail: 进程重启会丢掉未处理的任务（索引少几条，文件本身完好）；
    /// 若以后需要严格至少一次，升级路径是落盘任务表 + 启动补投。
    /// </para>
    /// </summary>
    public sealed class UploadJobQueue : IDisposable
    {
        private const int MaxRetained = 200;

        private readonly Channel<UploadJob> _channel;
        private readonly ConcurrentDictionary<string, UploadJob> _jobs = new(StringComparer.Ordinal);
        private readonly UploadIndex _index;

        private CancellationTokenSource? _cts;
        private Task? _worker;

        private long _pending;
        private long _running;
        private long _completed;
        private long _failed;
        private long _dropped;

        public UploadJobQueue(UploadIndex index)
        {
            _index = index;

            // 有界：上传洪峰时宁可丢"索引登记"也不拖慢 complete。
            // 消费者只有一个——哈希是磁盘 IO，多开只会互相抢磁头。
            _channel = Channel.CreateBounded<UploadJob>(new BoundedChannelOptions(1024)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
            });
        }

        /// <summary>入队。队列满时返回 null（文件已经传好，只是不登记秒传索引）。</summary>
        public string? Enqueue(string virtualPath, string fullPath, long size, string? owner)
        {
            var job = new UploadJob
            {
                Id = Guid.NewGuid().ToString("N"),
                VirtualPath = virtualPath,
                FullPath = fullPath,
                Size = size,
                Owner = owner,
                EnqueuedAt = DateTimeOffset.UtcNow,
            };

            // 先计数再投递：消费者可能立刻取走这条任务并把 Pending 减掉，
            // 反过来写会让计数短暂变成 -1，"待处理 + 运行 + 完成"当场对不上
            Interlocked.Increment(ref _pending);

            if (!_channel.Writer.TryWrite(job))
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                return null;
            }

            _jobs[job.Id] = job;
            Trim();
            return job.Id;
        }

        public UploadJob? Find(string id) =>
            !string.IsNullOrEmpty(id) && _jobs.TryGetValue(id, out var job) ? job : null;

        /// <summary>队列概况（设置页 / 监控面板可用）</summary>
        public (int Pending, int Running, int Completed, int Failed, int Dropped) Counts =>
            ((int)Interlocked.Read(ref _pending), (int)Interlocked.Read(ref _running),
             (int)Interlocked.Read(ref _completed), (int)Interlocked.Read(ref _failed),
             (int)Interlocked.Read(ref _dropped));

        /// <summary>最近的已完成任务（新的在前）</summary>
        public IReadOnlyList<UploadJob> Recent(string? owner, int limit)
        {
            return _jobs.Values
                .Where(job => owner == null || string.Equals(job.Owner, owner, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(job => job.EnqueuedAt)
                .Take(Math.Clamp(limit, 1, MaxRetained))
                .ToList();
        }

        public void Start()
        {
            if (_worker != null) return;
            _cts = new CancellationTokenSource();
            _worker = Task.Run(() => RunAsync(_cts.Token));
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _channel.Writer.TryComplete();

            if (_worker == null) return;

            // 给当前这一条任务一点收尾时间；再久就不等了，索引丢一条无所谓
            await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken))
                .ConfigureAwait(false);
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var job in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Decrement(ref _pending);
                    Interlocked.Increment(ref _running);
                    job.StartedAt = DateTimeOffset.UtcNow;

                    try
                    {
                        await using var stream = new FileStream(
                            job.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                            bufferSize: 64 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan);

                        var fingerprint = await FileFingerprint.ComputeAsync(stream, stream.Length, cancellationToken)
                            .ConfigureAwait(false);

                        job.Fingerprint = fingerprint;
                        _index.Remember(fingerprint, stream.Length, job.VirtualPath);
                        job.State = UploadJobState.Completed;
                        Interlocked.Increment(ref _completed);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        job.State = UploadJobState.Failed;
                        job.Error = e.Message;
                        Interlocked.Increment(ref _failed);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _running);
                        job.FinishedAt = DateTimeOffset.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停机
            }
        }

        /// <summary>只保留最近的任务记录，避免状态字典无界增长</summary>
        private void Trim()
        {
            if (_jobs.Count <= MaxRetained) return;

            foreach (var stale in _jobs.Values
                         .Where(job => job.State is UploadJobState.Completed or UploadJobState.Failed)
                         .OrderBy(job => job.EnqueuedAt)
                         .Take(_jobs.Count - MaxRetained)
                         .ToList())
            {
                _jobs.TryRemove(stale.Id, out _);
            }
        }

        public void Dispose()
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }

        public enum UploadJobState
        {
            Queued,
            Running,
            Completed,
            Failed,
        }

        /// <summary>一条收尾任务（对外只读快照，状态由队列写）</summary>
        public sealed class UploadJob
        {
            public string Id { get; init; } = string.Empty;
            public string VirtualPath { get; init; } = string.Empty;
            public string FullPath { get; init; } = string.Empty;
            public long Size { get; init; }
            public string? Owner { get; init; }
            public DateTimeOffset EnqueuedAt { get; init; }
            public DateTimeOffset? StartedAt { get; set; }
            public DateTimeOffset? FinishedAt { get; set; }
            public UploadJobState State { get; set; } = UploadJobState.Queued;
            public string? Fingerprint { get; set; }
            public string? Error { get; set; }
        }
    }
}
