using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HFS.Core.Uploads
{
    /// <summary>请求的分片偏移与服务端实际长度不一致。带出实际长度，客户端据此重同步而不是从头再来。</summary>
    public sealed class UploadOffsetMismatchException : Exception
    {
        public UploadOffsetMismatchException(long expectedOffset)
            : base("分片偏移与服务端进度不一致")
        {
            ExpectedOffset = expectedOffset;
        }

        /// <summary>服务端当前已收到的字节数</summary>
        public long ExpectedOffset { get; }
    }

    /// <summary>会话已被取消或已完成（例如 Find 拿到句柄之后、真正写盘之前被取消）。</summary>
    public sealed class UploadSessionClosedException : Exception
    {
        public UploadSessionClosedException()
            : base("上传会话已取消或已完成")
        {
        }
    }

    /// <summary>
    /// 断点续传会话。
    /// <para>
    /// 状态就是磁盘上的 <c>.part</c> 文件长度——不另外维护一份"已收到多少字节"的计数，
    /// 否则进程重启后计数归零而文件还在，两者对不上就会出现"续传成功但文件是坏的"。
    /// 会话表只保存"这个临时文件属于哪个目标、多大、谁在上传"。
    /// </para>
    /// </summary>
    public sealed class UploadSessionStore
    {
        private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
        private readonly string _directory;
        private readonly string _indexFile;
        private readonly object _persistGate = new();
        private readonly TimeSpan _ttl;

        private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

        public UploadSessionStore(string? directory, int sessionHours)
        {
            _directory = string.IsNullOrWhiteSpace(directory)
                ? Path.Combine(Path.GetTempPath(), "hfs-uploads")
                : Path.GetFullPath(directory);

            Directory.CreateDirectory(_directory);
            _indexFile = Path.Combine(_directory, "sessions.json");
            _ttl = TimeSpan.FromHours(sessionHours is > 0 and < 24 * 365 ? sessionHours : 24);
            Load();
        }

        public string TempDirectory => _directory;

        /// <summary>
        /// 开始或恢复一个上传。
        /// 恢复条件是"同目标 + 同大小 + 同用户"：够用且不需要客户端额外记状态——
        /// 浏览器刷新、断网重连、换个标签页继续传，都能自动接上。
        /// </summary>
        public Session Start(string targetPath, long expectedSize, string? owner)
        {
            SweepIfDue();

            var existing = _sessions.Values.FirstOrDefault(s =>
                !s.Finished
                && s.ExpectedSize == expectedSize
                && string.Equals(s.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Owner ?? string.Empty, owner ?? string.Empty, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.Touch();
                return existing;
            }

            var session = new Session(Guid.NewGuid().ToString("N"), targetPath, expectedSize, owner,
                Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".part"));

            _sessions[session.Id] = session;
            Persist();
            return session;
        }

        public Session? Find(string? id, string? owner)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            if (!_sessions.TryGetValue(id, out var session)) return null;

            // 会话按用户隔离：知道 id 不等于能往别人的上传里追加字节
            if (!string.Equals(session.Owner ?? string.Empty, owner ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                return null;

            session.Touch();
            return session;
        }

        /// <summary>把请求体追加到 offset 处，返回追加后的总长度。</summary>
        public async Task<long> AppendAsync(Session session, long offset, Stream body, long maxBytes, CancellationToken cancellationToken)
        {
            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // 等锁期间会话可能已被取消/提交：这里若继续 OpenOrCreate，会把已删的 .part 重新建出来，
                // 留下一个不在会话表里、Sweep 也只会当作陌生孤儿延迟清理的临时文件
                if (session.Finished) throw new UploadSessionClosedException();

                var current = CurrentLength(session);

                // 只接受"正好接在末尾"。允许回退会带来一个很隐蔽的后果：一个算错偏移的客户端
                // 拿 offset=0 发 1 个字节，就能把已经传好的 500 MB 截成 1 字节，而服务端还会回 200。
                // 要重来就 cancel 再从 0 开始，那是明确意图，不是副作用。
                if (offset != current)
                    throw new UploadOffsetMismatchException(current);

                var file = new FileStream(
                    session.TempFile,
                    FileMode.OpenOrCreate,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    options: FileOptions.Asynchronous);

                long written = 0;
                await using (file.ConfigureAwait(false))
                {
                    file.Seek(offset, SeekOrigin.Begin);

                    written = await CopyAsync(body, file, maxBytes, cancellationToken).ConfigureAwait(false);
                }

                session.Touch();
                return offset + written;
            }
            finally
            {
                session.Gate.Release();
            }
        }

        /// <summary>把临时文件提交到目标路径，并注销会话。</summary>
        public async Task FinishAsync(Session session, FileSystemService files, CancellationToken cancellationToken)
        {
            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var length = CurrentLength(session);
                if (session.ExpectedSize > 0 && length != session.ExpectedSize)
                    throw new InvalidOperationException($"文件尚未传完（{length}/{session.ExpectedSize} 字节）");

                // 先提交成功再注销会话：提交可能失败（目标同名目录、文件被占用、跨卷等）。
                // 先注销会让 .part 变成无主临时文件，用户既不能重试 complete，也不能 cancel 删除它
                await files.CommitUploadAsync(session.TargetPath, session.TempFile).ConfigureAwait(false);

                session.Finished = true;
                _sessions.TryRemove(session.Id, out _);
                Persist();
            }
            finally
            {
                session.Gate.Release();
            }
        }

        public void Cancel(Session? session) => Cancel(session, persist: true);

        private void Cancel(Session? session, bool persist)
        {
            if (session == null) return;

            // 先标记并摘表：之后到达的 Append（包括已拿到句柄、正在等锁的）进锁后看到 Finished 会直接拒绝
            session.Finished = true;
            _sessions.TryRemove(session.Id, out _);

            // 与正在进行的 append 互斥：不持锁删 .part 时，append 里的 FileMode.OpenOrCreate 会把它重新建出来。
            // 最多等 5 秒（单个分片的写入时长）；等不到就先尽力删，剩下的孤儿交给 Sweep 的 TTL 清理兜底，不阻塞调用方
            var acquired = false;
            try { acquired = session.Gate.Wait(TimeSpan.FromSeconds(5)); }
            catch (ObjectDisposedException) { }

            try
            {
                TryDelete(session.TempFile);
            }
            finally
            {
                if (acquired) session.Gate.Release();
            }

            if (persist) Persist();
        }

        public long CurrentLength(Session session)
        {
            try
            {
                var info = new FileInfo(session.TempFile);
                return info.Exists ? info.Length : 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

        /// <summary>
        /// 清理过期会话与"进程被杀后遗留"的临时文件。
        /// 每次 Start 都扫全表太浪费，5 分钟一次足够——过期会话本来就不要求精确到秒。
        /// </summary>
        public void SweepIfDue()
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastSweep < TimeSpan.FromMinutes(5)) return;
            _lastSweep = now;

            var removed = false;
            foreach (var session in _sessions.Values)
            {
                if (now - session.LastActive <= _ttl) continue;
                Cancel(session, persist: false);
                removed = true;
            }
            if (removed) Persist();

            try
            {
                // 先把"仍在使用"的临时文件名收进哈希集合，再逐个文件判断。
                // 原实现每个文件都遍历一遍会话表，会话与孤儿都多时是 O(文件数 × 会话数)。
                var inUse = new HashSet<string>(
                    _sessions.Values.Select(s => s.TempFile), StringComparer.OrdinalIgnoreCase);

                foreach (var file in Directory.EnumerateFiles(_directory, "*.part"))
                {
                    // 不在会话表里的 .part 一定是上次进程留下的孤儿
                    if (inUse.Contains(file)) continue;

                    var age = now - File.GetLastWriteTimeUtc(file);
                    if (age > _ttl) TryDelete(file);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 清理是尽力而为
            }
        }

        /// <summary>把会话索引落盘：进程重启后仍能按"目标 + 大小 + 用户"接上续传。</summary>
        private void Persist()
        {
            lock (_persistGate)
            {
                try
                {
                    var entries = _sessions.Values
                        .Select(s => new PersistedSession
                        {
                            Id = s.Id,
                            TargetPath = s.TargetPath,
                            ExpectedSize = s.ExpectedSize,
                            Owner = s.Owner,
                            TempFile = Path.GetFileName(s.TempFile),
                        })
                        .ToList();

                    // 临时名带 PID + 随机后缀：即便有异常实例或并发写入者，也不会互相把对方的 .tmp 覆盖
                    var temp = _indexFile + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, JsonSerializer.Serialize(entries));
                        File.Move(temp, _indexFile, overwrite: true);
                    }
                    catch
                    {
                        TryDelete(temp);
                        throw;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // 索引写失败不影响正在进行的上传，只是重启后无法续传
                }
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_indexFile)) return;
                var entries = JsonSerializer.Deserialize<List<PersistedSession>>(File.ReadAllText(_indexFile));
                if (entries == null) return;

                foreach (var entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.TargetPath))
                        continue;

                    // 只认目录内的 .part：索引是本地可改的，不能让里面的路径把会话指到共享目录之外
                    var file = Path.GetFileName(entry.TempFile);
                    if (string.IsNullOrEmpty(file)) continue;
                    var temp = Path.Combine(_directory, file);
                    if (!File.Exists(temp)) continue;

                    var session = new Session(entry.Id, entry.TargetPath, entry.ExpectedSize, entry.Owner, temp);
                    session.Restore(File.GetLastWriteTimeUtc(temp));
                    _sessions[entry.Id] = session;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // 索引损坏就从空会话开始，遗留 .part 仍由 TTL 清理
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        private static async Task<long> CopyAsync(Stream from, Stream to, long maxBytes, CancellationToken cancellationToken)
        {
            var buffer = new byte[64 * 1024];
            long total = 0;

            while (true)
            {
                var read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;

                total += read;
                if (maxBytes > 0 && total > maxBytes)
                    throw new InvalidOperationException("上传内容超过允许的大小上限");

                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await to.FlushAsync(cancellationToken).ConfigureAwait(false);
            return total;
        }

        /// <summary>落盘的会话索引（只存元数据，进度仍以 .part 文件长度为准）</summary>
        private sealed class PersistedSession
        {
            public string Id { get; set; } = string.Empty;
            public string TargetPath { get; set; } = string.Empty;
            public long ExpectedSize { get; set; }
            public string? Owner { get; set; }
            public string TempFile { get; set; } = string.Empty;
        }

        /// <summary>一次分片上传的会话状态</summary>
        public sealed class Session
        {
            internal Session(string id, string targetPath, long expectedSize, string? owner, string tempFile)
            {
                Id = id;
                TargetPath = targetPath;
                ExpectedSize = expectedSize;
                Owner = owner;
                TempFile = tempFile;
                LastActive = DateTimeOffset.UtcNow;
            }

            public string Id { get; }

            public string TargetPath { get; }

            public long ExpectedSize { get; }

            public string? Owner { get; }

            public string TempFile { get; }

            public DateTimeOffset LastActive { get; private set; }

            internal bool Finished
            {
                get => _finished;
                set => _finished = value;
            }

            private volatile bool _finished;

            /// <summary>同一个会话同一时刻只允许一个分片在写（并发追加会互相覆盖）</summary>
            internal SemaphoreSlim Gate { get; } = new(1, 1);

            internal void Touch() => LastActive = DateTimeOffset.UtcNow;

            internal void Restore(DateTimeOffset lastActive) => LastActive = lastActive;
        }
    }
}
