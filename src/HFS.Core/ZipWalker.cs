using System;
using System.Collections.Generic;
using System.IO;

namespace HFS.Core
{
    /// <summary>
    /// 惰性枚举 ZIP 待打包项。EntryName 是压缩包内相对路径，目录以 "/" 结尾且 FullPath 为 null。
    /// 不先物化整棵树的 FileInfo 列表：10 万文件的目录会白占几十 MB 内存。
    /// </summary>
    internal static class ZipWalker
    {
        private const string DescriptionFile = "descript.ion";

        public static IEnumerable<(string EntryName, string? FullPath)> Enumerate(
            FileSystemService service, string path)
        {
            var normalized = VirtualPath.Normalize(path);
            if (normalized == null) yield break;
            if (!service.TryResolvePath(normalized, out var fullPath)) yield break;

            if (File.Exists(fullPath))
            {
                yield return (Path.GetFileName(fullPath), fullPath);
                yield break;
            }
            if (!Directory.Exists(fullPath)) yield break;

            var baseName = normalized == "/" ? "root" : Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(baseName)) baseName = "root";

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            var stack = new Stack<(DirectoryInfo Dir, string Prefix)>();
            stack.Push((new DirectoryInfo(fullPath), baseName + "/"));

            while (stack.Count > 0)
            {
                var (dir, prefix) = stack.Pop();

                FileSystemInfo[] entries;
                try { entries = dir.GetFileSystemInfos("*", options); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

                foreach (var entry in entries)
                {
                    if (string.Equals(entry.Name, DescriptionFile, StringComparison.OrdinalIgnoreCase)) continue;

                    if (entry is DirectoryInfo sub)
                    {
                        // 空目录也要进包，否则“备份出来少一层空壳”是很常见的困惑
                        yield return (prefix + sub.Name + "/", null);
                        stack.Push((sub, prefix + sub.Name + "/"));
                    }
                    else
                    {
                        yield return (prefix + entry.Name, entry.FullName);
                    }
                }
            }
        }
    }
}
