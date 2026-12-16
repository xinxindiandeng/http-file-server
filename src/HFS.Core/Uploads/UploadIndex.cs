using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace HFS.Core.Uploads
{
    /// <summary>
    /// 内容索引：文件指纹 → 共享目录里的虚拟路径。
    /// <para>
    /// 秒传要回答的唯一问题："这个内容服务器上是否已经有一份？"。
    /// 索引只记录**经由上传提交的文件**，不主动扫描共享目录——
    /// 启动时把整个盘哈希一遍会让服务"开机即慢"，而实际收益只是让历史文件也能秒传。
    /// </para>
    /// <para>
    /// 落盘用追加式 JSONL 而不是整表重写：上传完成后索引只增不减，
    /// 每次上传把 5 万条 JSON 重新序列化一遍是纯浪费；崩溃留下的半行在加载时跳过即可。
    /// </para>
    /// </summary>
    public sealed class UploadIndex
    {
        private const int MaxEntries = 100_000;

        private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();
        private readonly object _ioGate = new();
        private readonly string _file;
        private readonly Timer? _flushTimer;

        private bool _dirty;
        private bool _compacting;

        public UploadIndex(string? filePath)
        {
            _file = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFullPath(filePath);
            Load();

            // 批量上传时不必每一条都立刻落盘：1 秒合并一次，进程被强杀最多丢最近 1 秒的索引
            if (_file.Length > 0)
                _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        public int Count
        {
            get { lock (_gate) return _entries.Count; }
        }

        /// <summary>
        /// 按指纹查一个可能的来源（虚拟路径）。只做大小匹配，文件是否还在由调用方解析后确认。
        /// </summary>
        public bool TryFind(string fingerprint, long size, out string virtualPath)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(fingerprint, out var entry) && entry.Size == size)
                {
                    virtualPath = entry.Path;
                    return true;
                }
            }

            virtualPath = string.Empty;
            return false;
        }

        /// <summary>把一份已落盘的内容登记为可秒传来源</summary>
        public void Remember(string fingerprint, long size, string virtualPath)
        {
            if (!FileFingerprint.IsValid(fingerprint) || string.IsNullOrWhiteSpace(virtualPath)) return;

            lock (_gate)
            {
                _entries[fingerprint] = new Entry(virtualPath, size, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                _dirty = true;

                if (_entries.Count > MaxEntries)
                {
                    // 超上限时丢掉最旧的一批：索引是"加速缓存"，丢条目只影响命中率，不影响正确性
                    foreach (var old in _entries
                                 .OrderBy(pair => pair.Value.Updated)
                                 .Take(_entries.Count - MaxEntries + MaxEntries / 10)
                                 .Select(pair => pair.Key)
                                 .ToList())
                    {
                        _entries.Remove(old);
                    }

                    _compacting = true;
                }
            }

            // 拷贝/秒传路径要求立刻可查：先写盘再返回，避免"刚传完就秒传不了"
            Flush();
        }

        /// <summary>来源已失效（文件被删/被改）时摘掉，避免下次拿到坏路径</summary>
        public void Forget(string fingerprint)
        {
            lock (_gate)
            {
                if (_entries.Remove(fingerprint))
                {
                    _dirty = true;
                    _compacting = true;
                }
            }
        }

        private void Load()
        {
            if (_file.Length == 0 || !File.Exists(_file)) return;

            try
            {
                foreach (var line in File.ReadLines(_file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    PersistedEntry? item;
                    try { item = JsonSerializer.Deserialize<PersistedEntry>(line); }
                    catch (JsonException) { continue; }   // 崩溃留下的半行

                    if (item == null || !FileFingerprint.IsValid(item.Fingerprint)) continue;
                    if (string.IsNullOrWhiteSpace(item.Path) || item.Size < 0) continue;

                    // 这些条目本来就来自磁盘，算作已落盘。否则第一次 Flush 会把整张表
                    // 再追加一遍，索引文件每次重启翻一倍（上限 10 万条时是几十 MB 的纯浪费）。
                    _entries[item.Fingerprint] = new Entry(item.Path, item.Size, item.Updated) { Written = true };
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 索引读不出来只是秒传不命中，不影响上传本身
            }
        }

        /// <summary>把新增条目追加到磁盘；超过上限时整表压缩重写</summary>
        private void Flush()
        {
            if (_file.Length == 0) return;

            // 落盘整体串行：定时器与多个上传同时走到这里时，压缩重写（写 tmp 再 rename）不能与
            // 追加写（AppendAllText）交错——否则 rename 会覆盖掉另一线程刚追加的条目
            lock (_ioGate)
            {
                lock (_gate)
                {
                    if (!_dirty) return;
                    _dirty = false;
                }

                try
                {
                    var directory = Path.GetDirectoryName(_file);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    if (_compacting)
                    {
                        lock (_gate) _compacting = false;

                        var lines = new StringBuilder();
                        lock (_gate)
                        {
                            foreach (var (fingerprint, entry) in _entries)
                            {
                                // 整表已经包含这条，标为已写盘：否则下次 Flush 会把它再追加一遍
                                entry.Written = true;
                                lines.Append(JsonSerializer.Serialize(new PersistedEntry
                                {
                                    Fingerprint = fingerprint,
                                    Path = entry.Path,
                                    Size = entry.Size,
                                    Updated = entry.Updated,
                                })).Append('\n');
                            }
                        }

                        // 临时名带 PID + 随机后缀：多进程/并发实例共用一个索引文件时不会抢同一个 .tmp
                        var temp = _file + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                        try
                        {
                            File.WriteAllText(temp, lines.ToString());
                            File.Move(temp, _file, overwrite: true);
                        }
                        catch
                        {
                            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                            throw;
                        }
                        return;
                    }

                    // 追加模式：一行一条，O(1) 写入
                    var pending = new StringBuilder();
                    var writtenKeys = new List<string>();
                    lock (_gate)
                    {
                        foreach (var (fingerprint, entry) in _entries)
                        {
                            if (entry.Written) continue;
                            entry.Written = true;
                            writtenKeys.Add(fingerprint);
                            pending.Append(JsonSerializer.Serialize(new PersistedEntry
                            {
                                Fingerprint = fingerprint,
                                Path = entry.Path,
                                Size = entry.Size,
                                Updated = entry.Updated,
                            })).Append('\n');
                        }
                    }

                    if (pending.Length > 0)
                    {
                        try
                        {
                            File.AppendAllText(_file, pending.ToString());
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                        {
                            // 本次没写进盘：把已标记的条目退回"未写盘"，
                            // 否则下次 Flush 会把它们当已落盘跳过，这几条索引永远补不回来
                            lock (_gate)
                            {
                                foreach (var key in writtenKeys)
                                    if (_entries.TryGetValue(key, out var entry)) entry.Written = false;
                            }
                            throw;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // 写失败下次再试；索引不是数据本身
                    lock (_gate) _dirty = true;
                }
            }
        }

        private sealed class Entry
        {
            public Entry(string path, long size, long updated)
            {
                Path = path;
                Size = size;
                Updated = updated;
            }

            public string Path { get; }
            public long Size { get; }
            public long Updated { get; }

            /// <summary>是否已经写进追加文件（压缩重写后需要重新标记）</summary>
            public bool Written { get; set; }
        }

        private sealed class PersistedEntry
        {
            public string Fingerprint { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public long Size { get; set; }
            public long Updated { get; set; }
        }
    }
}
