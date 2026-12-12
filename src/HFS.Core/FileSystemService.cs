using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Dtos;

namespace HFS.Core
{
    /// <summary>
    /// 共享目录的入口与安全边界。
    /// <para>
    /// 安全模型的唯一入口是 <see cref="ResolveTarget"/>：所有路径都必须经过它映射成物理路径，
    /// 其它方法一律不自行拼接路径。这样越权校验只有一处，不会因为新增功能而漏检。
    /// </para>
    /// <para>
    /// 具体职责按“读 / 写 / 打包 / 搜索”拆到同程序集的协作者里，
    /// 本类只保留挂载表、路径解析和对外 API。组合而非继承。
    /// </para>
    /// </summary>
    public sealed class FileSystemService
    {
        private readonly string _rootPath;
        private readonly string _rootWithSeparator;
        private readonly bool _followReparsePoints;

        // 虚拟主机每次请求的根覆盖；null 表示用默认根
        private readonly AsyncLocal<string?> _requestRoot = new();

        /// <summary>
        /// 挂载表：URL 第一段 → 独立的子服务。
        /// 用 volatile 引用整体替换，而不是加锁改字典：管理后台改挂载时，
        /// 正在枚举的请求要么看到旧表、要么看到新表，不会看到“改了一半的表”。
        /// </summary>
        private volatile IReadOnlyDictionary<string, FileSystemService> _mounts =
            new Dictionary<string, FileSystemService>(StringComparer.OrdinalIgnoreCase);

        /// <param name="rootPath">共享根目录的物理路径</param>
        /// <param name="followReparsePoints">
        /// 是否允许跟随符号链接/目录联接。默认 false：
        /// 跟随会在“根目录内部的链接指向根目录外部”时把共享内容泄露到根之外。
        /// </param>
        public FileSystemService(string rootPath, bool followReparsePoints = false)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("Root path cannot be empty", nameof(rootPath));

            var full = Path.GetFullPath(rootPath);
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 直接共享盘符根（"E:\"）时 trimmed 会退化成 "E:"，必须退回到带分隔符的形式，
            // 否则后续边界判定会全部失效
            _rootPath = string.IsNullOrEmpty(trimmed) || trimmed.EndsWith(':') ? full : trimmed;

            _rootWithSeparator = _rootPath.EndsWith(Path.DirectorySeparatorChar)
                ? _rootPath
                : _rootPath + Path.DirectorySeparatorChar;

            _followReparsePoints = followReparsePoints;

            Directory.CreateDirectory(_rootPath);
        }

        /// <summary>本服务的物理根目录（诊断与“同根才能移动”判断用）</summary>
        public string RootPath => _requestRoot.Value ?? _rootPath;

        internal string RootPathWithSeparator => _requestRoot.Value is { } root
            ? (root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar)
            : _rootWithSeparator;

        /// <summary>
        /// 虚拟主机：为当前请求临时切换根目录。
        /// <para>
        /// 用 AsyncLocal 而不是可变字段——服务是单例，多个请求并发时不能互相覆盖。
        /// 返回的 scope 必须 Dispose（用 using）：AsyncLocal 会随执行上下文流动，
        /// 不还原就会把根泄漏给同一上下文里的后续请求。
        /// </para>
        /// </summary>
        public IDisposable UseRoot(string? rootPath)
        {
            var previous = _requestRoot.Value;

            if (string.IsNullOrWhiteSpace(rootPath))
            {
                _requestRoot.Value = null;
                return new RootScope(this, previous);
            }

            var full = Path.GetFullPath(rootPath);
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 与构造函数同样的退化处理：直接共享盘符根时 trimmed 会变成 "E:"
            var normalized = string.IsNullOrEmpty(trimmed) || trimmed.EndsWith(':') ? full : trimmed;

            // 虚拟主机根不存在就建出来：配了就该可用，而不是首个请求 500
            Directory.CreateDirectory(normalized);

            _requestRoot.Value = normalized;
            return new RootScope(this, previous);
        }

        private sealed class RootScope : IDisposable
        {
            private readonly FileSystemService _owner;
            private string? _previous;

            internal RootScope(FileSystemService owner, string? previous)
            {
                _owner = owner;
                _previous = previous;
            }

            public void Dispose()
            {
                _owner._requestRoot.Value = _previous;
                _previous = null;
            }
        }

        internal IReadOnlyDictionary<string, FileSystemService> Mounts => _mounts;

        // ---------------------------------------------------------------- 挂载（VFS）

        /// <summary>
        /// 重建挂载表。返回被跳过的条目及原因，供启动日志/管理后台如实展示——
        /// 静默忽略一个配错的挂载点，用户只会看到“目录不见了”。
        /// </summary>
        public IReadOnlyList<string> SetMounts(IEnumerable<VirtualMount> mounts)
        {
            var problems = new List<string>();
            var map = new Dictionary<string, FileSystemService>(StringComparer.OrdinalIgnoreCase);

            foreach (var mount in mounts ?? Enumerable.Empty<VirtualMount>())
            {
                var name = (mount.Name ?? string.Empty).Trim();
                if (!IsValidMountName(name))
                {
                    problems.Add($"虚拟目录名「{name}」非法（不能为空、不能含 / \\ : 或 . ..）");
                    continue;
                }

                var physical = (mount.Path ?? string.Empty).Trim();
                if (physical.Length == 0)
                {
                    problems.Add($"虚拟目录「{name}」没有配置路径");
                    continue;
                }

                string resolved;
                try
                {
                    resolved = Path.IsPathRooted(physical)
                        ? Path.GetFullPath(physical)
                        : Path.GetFullPath(Path.Combine(_rootPath, physical));
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    problems.Add($"虚拟目录「{name}」路径非法：{physical}");
                    continue;
                }

                if (!Directory.Exists(resolved))
                {
                    problems.Add($"虚拟目录「{name}」指向的目录不存在：{resolved}");
                    continue;
                }

                map[name] = new FileSystemService(resolved, _followReparsePoints);
            }

            _mounts = map;
            return problems;
        }

        /// <summary>当前挂载点名字（管理后台展示用）</summary>
        public IReadOnlyList<string> MountNames => _mounts.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        private static bool IsValidMountName(string name)
        {
            if (name.Length == 0 || name.Length > 100) return false;
            if (name is "." or "..") return false;
            if (name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return false;
            foreach (var ch in name)
            {
                if (ch < 0x20 || ch == 0x7F) return false;
            }
            return name.Trim() == name;
        }

        /// <summary>该虚拟路径是否正好是某个挂载点本身（挂载根不可删除/重命名/移动）</summary>
        internal bool IsMountRoot(string normalizedPath)
        {
            if (normalizedPath == "/" || normalizedPath.Length < 2) return false;
            if (normalizedPath.IndexOf('/', 1) >= 0) return false;
            return _mounts.ContainsKey(normalizedPath[1..]);
        }

        // ---------------------------------------------------------------- 路径解析

        /// <summary>
        /// 把虚拟路径解析为“哪个服务的哪个物理路径”。
        /// 第一段命中挂载点就整体转交给子服务，子服务自己没有挂载表，因此最多一层转发。
        /// </summary>
        public bool ResolveTarget(string? virtualPath, out FileSystemService owner, out string fullPath)
        {
            owner = this;
            fullPath = string.Empty;

            var normalized = VirtualPath.Normalize(virtualPath);
            if (normalized == null) return false;

            var mounts = _mounts;
            if (mounts.Count > 0 && normalized.Length > 1)
            {
                var slash = normalized.IndexOf('/', 1);
                var first = slash < 0 ? normalized[1..] : normalized[1..slash];

                if (first.Length > 0 && mounts.TryGetValue(first, out var child))
                {
                    var rest = slash < 0 ? "/" : normalized[slash..];
                    if (!child.TryResolvePhysical(rest, out fullPath)) return false;
                    owner = child;
                    return true;
                }
            }

            return TryResolvePhysical(normalized, out fullPath);
        }

        /// <summary>
        /// 把虚拟路径解析为根目录内的物理路径。
        /// 越权判定用“根目录 + 分隔符”作为前缀，而不是直接用根目录字符串，
        /// 否则 root="E:\share" 会把兄弟目录 "E:\share2" 判为合法（经典前缀绕过）。
        /// </summary>
        private bool TryResolvePhysical(string? virtualPath, out string fullPath)
        {
            fullPath = string.Empty;

            var normalized = VirtualPath.Normalize(virtualPath);
            if (normalized == null) return false;

            var root = RootPath;
            var rootWithSeparator = RootPathWithSeparator;

            var relative = normalized.TrimStart('/');
            string combined;
            try
            {
                combined = relative.Length == 0
                    ? root
                    : Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            // 边界判定：必须等于根目录本身，或以 “根目录\” 开头
            if (!string.Equals(combined, root, StringComparison.OrdinalIgnoreCase)
                && !combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 重解析点（符号链接 / 目录联接）可以让路径在字符串上“在根内”、实际“在根外”
            if (!_followReparsePoints && HasReparsePointBelow(combined))
            {
                return false;
            }

            fullPath = combined;
            return true;
        }

        /// <summary>只要物理路径、不关心归属服务时的简写（供协作者使用）</summary>
        internal bool TryResolvePath(string? virtualPath, out string fullPath)
            => ResolveTarget(virtualPath, out _, out fullPath);

        /// <summary>
        /// 检查从 fullPath 向上到根目录之间是否有重解析点。
        /// </summary>
        private bool HasReparsePointBelow(string fullPath)
        {
            var current = fullPath;
            var root = RootPath;
            var rootWithSeparator = RootPathWithSeparator;
            while (!string.IsNullOrEmpty(current)
                   && current.Length > root.Length
                   && current.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 路径还不存在（上传/新建目录场景）—— 继续检查其父级
                }
                current = Path.GetDirectoryName(current);
            }
            return false;
        }

        // ---------------------------------------------------------------- 对外 API（委托给协作者）

        public Task<FolderDto?> ListAsync(string path, ListOptions options, CancellationToken cancellationToken)
            => FolderListing.ListAsync(this, path, options, cancellationToken);

        public Task<FileContent?> OpenReadAsync(string path, CancellationToken cancellationToken)
            => FileMutations.OpenReadAsync(this, path, cancellationToken);

        public Task SaveFileAsync(string path, Stream content, CancellationToken cancellationToken)
            => FileMutations.SaveFileAsync(this, path, content, cancellationToken);

        public Task CommitUploadAsync(string targetPath, string tempFile)
            => FileMutations.CommitUploadAsync(this, targetPath, tempFile);

        public Task DeleteAsync(string path, CancellationToken cancellationToken)
            => FileMutations.DeleteAsync(this, path, cancellationToken);

        public Task CreateFolderAsync(string path, CancellationToken cancellationToken)
            => FileMutations.CreateFolderAsync(this, path, cancellationToken);

        public Task RenameAsync(string path, string newName, CancellationToken cancellationToken)
            => FileMutations.RenameAsync(this, path, newName, cancellationToken);

        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
            => FileMutations.MoveAsync(this, fromPath, toPath, cancellationToken);

        public IEnumerable<(string EntryName, string? FullPath)> EnumerateForZip(string path)
            => ZipWalker.Enumerate(this, path);

        public Task<IReadOnlyList<NodeDto>> SearchAsync(
            string pattern, string? path, int limit, CancellationToken cancellationToken)
            => FolderSearch.SearchAsync(this, pattern, path, limit, cancellationToken);
    }

    /// <summary>一条挂载配置（配置层 → 服务层的传输形态）</summary>
    public readonly record struct VirtualMount(string Name, string Path);
}
