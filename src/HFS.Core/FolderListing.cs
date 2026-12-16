using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Dtos;

namespace HFS.Core
{
    /// <summary>
    /// 目录列举：把物理目录 + 挂载点转成 <see cref="FolderDto"/>。
    /// 从 <see cref="FileSystemService"/> 拆出，只做“读”，不碰写入与权限边界。
    /// </summary>
    internal static class FolderListing
    {
        /// <summary>4DOS/Total Commander 约定的目录注释文件</summary>
        private const string DescriptionFile = "descript.ion";

        public static Task<FolderDto?> ListAsync(
            FileSystemService service, string path, ListOptions options, CancellationToken cancellationToken)
        {
            options ??= new ListOptions();

            var normalized = VirtualPath.Normalize(path);
            if (normalized == null) return Task.FromResult<FolderDto?>(null);
            if (!service.ResolveTarget(normalized, out var owner, out var fullPath))
                return Task.FromResult<FolderDto?>(null);
            if (!Directory.Exists(fullPath)) return Task.FromResult<FolderDto?>(null);

            var dir = new DirectoryInfo(fullPath);
            var filter = string.IsNullOrWhiteSpace(options.Filter) ? null : options.Filter.Trim();

            // 只收集"排序需要的最小元数据"，NodeDto（含虚拟路径字符串、注释）留到分页后再建。
            // 排序本身仍要全量数据，省不掉；省掉的是每个条目的对象与路径字符串分配。
            var entries = new List<Entry>(64);
            var descriptions = ReadDescriptions(fullPath);
            var prefix = normalized == "/" ? "/" : normalized + "/";

            try
            {
                foreach (var info in dir.EnumerateFileSystemInfos("*", new EnumerationOptions
                         {
                             IgnoreInaccessible = true,
                             RecurseSubdirectories = false,
                             AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                         }))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // 注释文件本身是元数据，不是给人下载的内容
                    if (string.Equals(info.Name, DescriptionFile, StringComparison.OrdinalIgnoreCase)) continue;

                    if (filter != null && info.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    // 权限过滤在排序/分页之前完成，Total 与页码都只描述调用方看得到的那部分
                    if (options.Visible != null
                        && !options.Visible(prefix + info.Name, info is DirectoryInfo))
                        continue;

                    entries.Add(Entry.FromFileSystem(info));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 目录在枚举途中被删除 / 无权限：返回已枚举到的部分，而不是 500
                if (entries.Count == 0 && !(ReferenceEquals(owner, service) && normalized == "/"))
                    return Task.FromResult<FolderDto?>(null);
            }

            // 根目录额外列出挂载点。它们不是磁盘上的子目录，只能在这里注入
            if (ReferenceEquals(owner, service) && normalized == "/")
            {
                foreach (var pair in service.Mounts)
                {
                    if (filter != null && pair.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (options.Visible != null && !options.Visible("/" + pair.Key, true)) continue;

                    DateTimeOffset? modified = null;
                    try { modified = new DirectoryInfo(pair.Value.RootPath).LastWriteTimeUtc; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

                    entries.Add(Entry.FromMount(pair.Key, modified));
                }
            }

            // 文件夹始终排在文件前面，便于浏览；同组内按用户选择的字段排序
            var total = entries.Count;
            entries.Sort((a, b) => Compare(a, b, options.Sort, options.Descending));

            var paged = new List<NodeDto>(Math.Min(options.PageSize, entries.Count));
            var skip = (long)(options.Page - 1) * options.PageSize;
            if (skip < entries.Count)
            {
                for (var i = (int)skip; i < entries.Count && paged.Count < options.PageSize; i++)
                {
                    var entry = entries[i];
                    paged.Add(entry.Mount ?? ToDto(entry, normalized, descriptions));
                }
            }

            var name = normalized == "/"
                ? (dir.Name.Length == 0 ? "Root" : dir.Name)
                : dir.Name;

            return Task.FromResult<FolderDto?>(new FolderDto
            {
                Name = name,
                VirtualPath = normalized,
                Children = paged,
                Total = total,
                Page = options.Page,
                PageSize = options.PageSize
            });
        }

        /// <summary>排序用的轻量条目；分页后才转成对外 DTO。</summary>
        private readonly struct Entry
        {
            private Entry(string name, bool isFolder, long size, DateTimeOffset? modified, NodeDto? mount)
            {
                Name = name;
                IsFolder = isFolder;
                Size = size;
                Modified = modified;
                Mount = mount;
            }

            public string Name { get; }

            public bool IsFolder { get; }

            public long Size { get; }

            public DateTimeOffset? Modified { get; }

            /// <summary>挂载点的 DTO 只有几个，直接建好；普通条目为 null</summary>
            public NodeDto? Mount { get; }

            public static Entry FromFileSystem(FileSystemInfo info)
            {
                var isFolder = info is DirectoryInfo;
                long size = 0;
                DateTimeOffset? modified = null;

                try
                {
                    if (!isFolder && info is FileInfo fi) size = fi.Length;
                    modified = info.LastWriteTimeUtc;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 元数据读不到（文件刚被删除等）：保留 size=0
                }

                return new Entry(info.Name, isFolder, size, modified, null);
            }

            public static Entry FromMount(string name, DateTimeOffset? modified) => new(
                name, isFolder: true, size: 0, modified,
                mount: new NodeDto
                {
                    Name = name,
                    VirtualPath = "/" + name,
                    IsFolder = true,
                    Modified = modified,
                    IsMount = true
                });
        }

        /// <summary>文件夹(0) 在前、文件(1) 在后；降序只反转同组内的比较，不把文件夹挪到后面。</summary>
        private static int Compare(Entry a, Entry b, NodeSort sort, bool descending)
        {
            var folder = (a.IsFolder ? 0 : 1).CompareTo(b.IsFolder ? 0 : 1);
            if (folder != 0) return folder;

            var result = sort switch
            {
                NodeSort.Size => a.Size.CompareTo(b.Size),
                NodeSort.Modified => (a.Modified ?? DateTimeOffset.MinValue)
                    .CompareTo(b.Modified ?? DateTimeOffset.MinValue),
                _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            };

            if (!descending || result == 0) return result;
            return result > 0 ? -1 : 1;
        }

        private static NodeDto ToDto(
            Entry entry, string parentVirtualPath, IReadOnlyDictionary<string, string> descriptions)
        {
            var prefix = parentVirtualPath == "/" ? "/" : parentVirtualPath + "/";
            descriptions.TryGetValue(entry.Name, out var description);

            return new NodeDto
            {
                Name = entry.Name,
                VirtualPath = prefix + entry.Name,
                IsFolder = entry.IsFolder,
                Size = entry.Size,
                Modified = entry.Modified,
                Description = string.IsNullOrWhiteSpace(description) ? null : description
            };
        }

        /// <summary>
        /// 读取 descript.ion：一行一条 <c>文件名 注释</c>，文件名含空格时可加双引号。
        /// 解析失败就当作没有注释——注释是锦上添花，不该让目录列表报错。
        /// </summary>
        private static Dictionary<string, string> ReadDescriptions(string directory)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var file = Path.Combine(directory, DescriptionFile);
            if (!File.Exists(file)) return map;

            try
            {
                foreach (var raw in File.ReadLines(file, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] is '#' or ';') continue;

                    string name;
                    string text;

                    if (line[0] == '"')
                    {
                        var end = line.IndexOf('"', 1);
                        if (end < 0) continue;
                        name = line[1..end];
                        text = line[(end + 1)..].Trim();
                    }
                    else
                    {
                        var space = line.IndexOfAny(new[] { ' ', '\t' });
                        if (space < 0) { name = line; text = string.Empty; }
                        else { name = line[..space]; text = line[(space + 1)..].Trim(); }
                    }

                    if (name.Length > 0) map[name] = text;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 注释文件读不了：忽略
            }

            return map;
        }
    }
}
