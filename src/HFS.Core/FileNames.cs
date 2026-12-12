using System;
using System.IO;
using System.Linq;

namespace HFS.Core
{
    /// <summary>
    /// 文件名规则。原先内联在 Controller 里，但"上传时清洗"和"重命名时校验"是同一套规则，
    /// 分处两地必然漂移（比如一边挡了 CON，另一边没挡）。
    /// </summary>
    public static class FileNames
    {
        /// <summary>Windows 保留设备名。创建时会打开设备而不是文件，是历史上真实存在的挂马路径。</summary>
        private static readonly string[] ReservedDeviceNames =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

        /// <summary>
        /// 清洗上传文件名。
        /// 浏览器可能提交 "..\..\x" 或 "C:\evil.txt"：先取纯文件名，再剔除非法字符与设备名。
        /// 返回 null 表示这个文件名不可用。
        /// </summary>
        public static string? Sanitize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            // 同时按两种分隔符切，去掉客户端可能带上的路径部分
            var name = raw.Replace('\\', '/');
            var idx = name.LastIndexOf('/');
            if (idx >= 0) name = name[(idx + 1)..];

            name = new string(name.Where(c => Array.IndexOf(InvalidChars, c) < 0).ToArray()).Trim();
            name = name.TrimEnd('.', ' ');          // Windows 会忽略结尾的点和空格

            if (name.Length == 0 || name is "." or "..") return null;
            if (name.Length > 200) return null;

            var stem = Path.GetFileNameWithoutExtension(name);
            if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
                name = "_" + name;

            return name;
        }

        /// <summary>校验"新名称"（重命名场景）。返回 null 表示合法，否则返回原因。</summary>
        public static string? ValidateNewName(string? raw)
        {
            var name = (raw ?? string.Empty).Trim();
            if (name.Length == 0) return "名称不能为空";
            if (name is "." or "..") return "名称不能是 . 或 ..";
            if (name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return "名称不能包含路径分隔符";
            if (name.IndexOfAny(InvalidChars) >= 0) return "名称包含非法字符";
            if (name.Length > 200) return "名称过长";
            if (name.EndsWith('.') || name.EndsWith(' ')) return "名称不能以点或空格结尾";

            var stem = Path.GetFileNameWithoutExtension(name);
            if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
                return "这是系统保留名称";

            return null;
        }
    }
}
