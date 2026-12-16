using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Dtos;

namespace HFS.Core
{
    /// <summary>
    /// 文件写入类操作：保存、提交分片、删除、新建、重命名、移动。
    /// 全部经由 <see cref="FileSystemService"/> 的解析能力，越权校验仍只有一处。
    /// </summary>
    internal static class FileMutations
    {
        public static Task<FileContent?> OpenReadAsync(
            FileSystemService service, string path, CancellationToken cancellationToken)
        {
            if (!service.TryResolvePath(path, out var fullPath)) return Task.FromResult<FileContent?>(null);
            if (!File.Exists(fullPath)) return Task.FromResult<FileContent?>(null);

            try
            {
                // useAsync: true —— 让 CopyToAsync 走真正的异步 IO，不占用线程池线程；
                // FileShare.ReadWrite | Delete 允许边下载边被其它程序写入/替换
                var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan);

                var fileName = Path.GetFileName(fullPath);
                return Task.FromResult<FileContent?>(
                    new FileContent(stream, fileName, MimeTypes.FromFileName(fileName),
                        File.GetLastWriteTimeUtc(fullPath)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Task.FromResult<FileContent?>(null);
            }
        }

        public static async Task SaveFileAsync(
            FileSystemService service, string path, Stream content, CancellationToken cancellationToken)
        {
            if (!service.TryResolvePath(path, out var fullPath))
                throw new UnauthorizedAccessException("路径非法或超出共享根目录");

            if (string.Equals(fullPath, service.RootPath, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("不能以根目录作为文件名");

            // 文件名部分必须单独校验：允许子目录，但每一段都不能是 . / ..
            var fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
                throw new UnauthorizedAccessException("文件名非法");

            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // FileMode.Create 会跟随已存在的符号链接写穿到根外，这里先显式拒绝链接目标
            if (File.Exists(fullPath)
                && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException("拒绝写入符号链接");
            }

            var stream = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous);

            await using (stream.ConfigureAwait(false))
            {
                await content.CopyToAsync(stream, 64 * 1024, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 把已经落盘的临时文件“提交”为目标文件。
        /// 分片上传若最后再复制一遍，等于把 10GB 读两次写两次；同卷改名是零拷贝。
        /// </summary>
        public static Task CommitUploadAsync(FileSystemService service, string targetPath, string tempFile)
        {
            if (!service.TryResolvePath(targetPath, out var fullPath))
                throw new UnauthorizedAccessException("路径非法或超出共享根目录");

            if (string.Equals(fullPath, service.RootPath, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("不能以根目录作为文件名");

            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            if (Directory.Exists(fullPath))
                throw new InvalidOperationException("目标位置已存在同名文件夹");

            // 源临时文件不在时先失败：绝不能先删旧目标再改名，
            // 否则临时文件被清理/丢失时会把用户已有文件一并弄丢
            if (!File.Exists(tempFile))
                throw new FileNotFoundException("上传临时文件不存在", tempFile);

            CommitReplace(tempFile, fullPath);
            return Task.CompletedTask;
        }

        /// <summary>
        /// 用临时文件原子替换目标。同卷直接改名；跨卷（或改名返回 EXDEV/ERROR_NOT_SAME_DEVICE）
        /// 先复制到目标同目录暂存文件再改名，任何一步失败都保留原目标。
        /// </summary>
        private static void CommitReplace(string tempFile, string fullPath)
        {
            var sameRoot = string.Equals(
                Path.GetPathRoot(Path.GetFullPath(tempFile)),
                Path.GetPathRoot(Path.GetFullPath(fullPath)),
                StringComparison.OrdinalIgnoreCase);

            if (sameRoot)
            {
                try
                {
                    File.Move(tempFile, fullPath, overwrite: true);
                    return;
                }
                catch (IOException e) when ((e.HResult & 0xFFFF) is 17 or 18 && File.Exists(tempFile))
                {
                    // 17 = ERROR_NOT_SAME_DEVICE（Windows），18 = EXDEV（Unix 跨文件系统挂载）：落到复制路径
                }
            }

            var staging = fullPath + ".hfs-commit-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.Copy(tempFile, staging, overwrite: true);
                File.Move(staging, fullPath, overwrite: true);
                try { File.Delete(tempFile); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            finally
            {
                try { if (File.Exists(staging)) File.Delete(staging); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }

        public static Task DeleteAsync(FileSystemService service, string path, CancellationToken cancellationToken)
        {
            var normalized = VirtualPath.Normalize(path);
            if (normalized == null) throw new FileNotFoundException("路径非法或不存在");
            if (service.IsMountRoot(normalized)) throw new InvalidOperationException("虚拟目录是挂载点，请从配置中移除");

            if (!service.TryResolvePath(normalized, out var fullPath))
                throw new FileNotFoundException("路径非法或不存在");

            if (string.Equals(fullPath, service.RootPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不允许删除共享根目录");

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            else if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else
            {
                throw new FileNotFoundException("路径不存在");
            }

            return Task.CompletedTask;
        }

        public static Task CreateFolderAsync(FileSystemService service, string path, CancellationToken cancellationToken)
        {
            if (!service.TryResolvePath(path, out var fullPath))
                throw new UnauthorizedAccessException("路径非法或超出共享根目录");

            if (!Directory.Exists(fullPath)) Directory.CreateDirectory(fullPath);
            return Task.CompletedTask;
        }

        public static Task RenameAsync(
            FileSystemService service, string path, string newName, CancellationToken cancellationToken)
        {
            var normalized = VirtualPath.Normalize(path);
            if (normalized == null) throw new FileNotFoundException("路径不存在");
            if (service.IsMountRoot(normalized)) throw new InvalidOperationException("虚拟目录是挂载点，不能重命名");

            if (!service.TryResolvePath(normalized, out var fullPath))
                throw new FileNotFoundException("路径不存在");

            if (string.Equals(fullPath, service.RootPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不允许重命名共享根目录");

            var trimmed = ValidateName(newName);
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory)) throw new InvalidOperationException("无法重命名根目录");

            var newFullPath = Path.Combine(directory, trimmed);
            if (!newFullPath.StartsWith(service.RootPathWithSeparator, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("目标路径超出共享根目录");

            if (File.Exists(newFullPath) || Directory.Exists(newFullPath))
                throw new InvalidOperationException("目标名称已存在");

            if (File.Exists(fullPath)) File.Move(fullPath, newFullPath);
            else if (Directory.Exists(fullPath)) Directory.Move(fullPath, newFullPath);
            else throw new FileNotFoundException("路径不存在");

            return Task.CompletedTask;
        }

        /// <summary>
        /// 移动 / 剪切到另一个目录。
        /// 只允许在同一个物理根内：跨根（含跨挂载点）走 File.Move 会抛 IOException 并留下
        /// 半个状态，而“先复制再删”在大文件上又是一次隐式长事务。明确拒绝比默默实现一半好。
        /// </summary>
        public static Task MoveAsync(
            FileSystemService service, string fromPath, string toPath, CancellationToken cancellationToken)
        {
            var fromNormalized = VirtualPath.Normalize(fromPath);
            var toNormalized = VirtualPath.Normalize(toPath);
            if (fromNormalized == null || toNormalized == null) throw new FileNotFoundException("路径非法");
            if (service.IsMountRoot(fromNormalized)) throw new InvalidOperationException("虚拟目录是挂载点，不能移动");

            if (!service.ResolveTarget(fromNormalized, out var fromOwner, out var source))
                throw new FileNotFoundException("源路径不存在");
            if (!service.ResolveTarget(toNormalized, out var toOwner, out var destination))
                throw new UnauthorizedAccessException("目标路径非法");

            if (!ReferenceEquals(fromOwner, toOwner))
                throw new InvalidOperationException("不支持跨虚拟目录移动");

            if (!File.Exists(source) && !Directory.Exists(source))
                throw new FileNotFoundException("源路径不存在");

            if (File.Exists(destination) || Directory.Exists(destination))
                throw new InvalidOperationException("目标位置已存在同名项");

            // 不能把目录移到它自己的子树里（Directory.Move 会抛 IOException，错误信息还很难懂）
            if (Directory.Exists(source)
                && (destination + Path.DirectorySeparatorChar)
                    .StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("不能把目录移动到它自己的子目录中");
            }

            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            if (File.Exists(source)) File.Move(source, destination);
            else Directory.Move(source, destination);

            return Task.CompletedTask;
        }

        private static string ValidateName(string? newName)
        {
            var problem = FileNames.ValidateNewName(newName);
            if (problem != null) throw new ArgumentException(problem);
            return newName!.Trim();
        }
    }
}
