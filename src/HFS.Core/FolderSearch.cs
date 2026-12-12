using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Dtos;

namespace HFS.Core
{
    /// <summary>递归搜索。结果按“文件真正所属的服务”计算相对路径，避免挂载点下搜出 ../</summary>
    internal static class FolderSearch
    {
        /// <summary>单次搜索允许返回的最大条数，防止被当作磁盘探针滥用</summary>
        private const int MaxSearchLimit = 500;

        public static Task<IReadOnlyList<NodeDto>> SearchAsync(
            FileSystemService service, string pattern, string? path, int limit, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return Task.FromResult<IReadOnlyList<NodeDto>>(Array.Empty<NodeDto>());

            var normalized = VirtualPath.Normalize(path);
            if (normalized == null) return Task.FromResult<IReadOnlyList<NodeDto>>(Array.Empty<NodeDto>());

            if (!service.ResolveTarget(normalized, out var owner, out var fullPath) || !Directory.Exists(fullPath))
                return Task.FromResult<IReadOnlyList<NodeDto>>(Array.Empty<NodeDto>());

            // 相对路径必须由“文件真正所属的服务”来算：从挂载点内部搜索时，
            // 用根服务的 RootPath 去减会得到 "../其它盘/..."，点开就是 404。
            return SearchLocalAsync(owner, pattern, fullPath, MountSegment(service, normalized), limit,
                cancellationToken);
        }

        private static Task<IReadOnlyList<NodeDto>> SearchLocalAsync(
            FileSystemService service, string pattern, string fullPath, string prefix, int limit,
            CancellationToken cancellationToken)
        {
            var results = new List<NodeDto>();

            var capped = limit <= 0 ? 100 : (limit > MaxSearchLimit ? MaxSearchLimit : limit);

            // 通配符与非法字符会改变 Directory 匹配语义（"*" 可枚举一切），做转义式清洗
            var safePattern = new string(pattern
                .Where(c => c != '*' && c != '?' && Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0)
                .ToArray());
            if (safePattern.Length == 0) return Task.FromResult<IReadOnlyList<NodeDto>>(results);

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            try
            {
                // EnumerateFileSystemInfos 是惰性的：命中够数就 break，
                // 不会像 GetFileSystemEntries 那样先物化整个数组
                foreach (var info in new DirectoryInfo(fullPath).EnumerateFileSystemInfos("*" + safePattern + "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (info.Name.IndexOf(safePattern, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    var relative = Path.GetRelativePath(service.RootPath, info.FullName).Replace('\\', '/');
                    var virtualPath = prefix + (relative.StartsWith('/') ? relative : "/" + relative);

                    results.Add(new NodeDto
                    {
                        Name = info.Name,
                        VirtualPath = virtualPath,
                        IsFolder = info is DirectoryInfo,
                        Size = info is FileInfo fi ? SafeLength(fi) : 0,
                        Modified = SafeModified(info)
                    });

                    if (results.Count >= capped) break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 递归途中遇到无权限目录：返回已收集结果
            }

            return Task.FromResult<IReadOnlyList<NodeDto>>(results);
        }

        /// <summary>若路径第一段是挂载点，返回 "/挂载名"，否则空串</summary>
        private static string MountSegment(FileSystemService service, string normalized)
        {
            if (normalized.Length < 2) return string.Empty;

            var slash = normalized.IndexOf('/', 1);
            var first = slash < 0 ? normalized[1..] : normalized[1..slash];
            return first.Length > 0 && service.Mounts.ContainsKey(first) ? "/" + first : string.Empty;
        }

        private static long SafeLength(FileInfo fi)
        {
            try { return fi.Length; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        }

        private static DateTimeOffset? SafeModified(FileSystemInfo info)
        {
            try { return info.LastWriteTimeUtc; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }
}
