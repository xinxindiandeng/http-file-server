using System;
using System.IO;

namespace HFS.Core
{
    /// <summary>
    /// 运行期数据目录的唯一来源：配置、密钥、证书、日志、上传临时文件、共享目录都从这里派生。
    /// <para>
    /// 默认是程序目录下的 <c>data</c>，保证"二进制归二进制、数据归数据"，
    /// 升级/回滚只替换程序文件，不会连带删掉用户数据。
    /// 需要把数据放到别的盘时设置环境变量 <c>HFS_DATA_DIR</c>（绝对路径，或相对程序目录）。
    /// </para>
    /// </summary>
    public static class HfsPaths
    {
        /// <summary>数据根目录（绝对路径，已创建）</summary>
        public static string DataDirectory { get; }

        /// <summary>是否由 HFS_DATA_DIR 指定（指定时不做旧数据搬迁，完全按用户选择走）</summary>
        public static bool IsCustom { get; }

        static HfsPaths()
        {
            var configured = Environment.GetEnvironmentVariable("HFS_DATA_DIR");
            IsCustom = !string.IsNullOrWhiteSpace(configured);

            DataDirectory = IsCustom
                ? Create(Path.GetFullPath(Path.IsPathRooted(configured!)
                    ? configured!
                    : Path.Combine(AppContext.BaseDirectory, configured!)))
                : CreateDefault();

            // 旧版把数据散落在程序目录；默认布局首次启动时一次性搬过来，避免升级后"配置/共享文件全没了"。
            // ponytail: 只搬一次，搬不动（文件被占用等）就留在原处，不阻塞启动。
            if (!IsCustom) MigrateLegacy();
        }

        /// <summary>数据目录下的路径。传入相对文件名即可，不接受再向上跳目录。</summary>
        public static string Get(string name) => Path.Combine(DataDirectory, name);

        private static string CreateDefault()
        {
            var preferred = Path.Combine(AppContext.BaseDirectory, "data");
            try
            {
                Directory.CreateDirectory(preferred);
                return preferred;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 程序目录只读（装在 Program Files）：退到当前用户的数据目录，而不是直接起不来
                var userRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(userRoot)) userRoot = Path.GetTempPath();
                return Create(Path.Combine(userRoot, "HFS"));
            }
        }

        private static string Create(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                return directory;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"无法创建数据目录：{directory}。请检查权限，或用环境变量 HFS_DATA_DIR 指向可写目录。", e);
            }
        }

        private static void MigrateLegacy()
        {
            var baseDir = AppContext.BaseDirectory;

            foreach (var name in new[]
                     {
                         "hfs-jwt.key", "hfs-cert.pfx", "hfs-cert-upload.pfx", "hfs-desktop.json"
                     })
            {
                var source = Path.Combine(baseDir, name);
                if (!File.Exists(source)) continue;
                try { File.Move(source, Get(name), overwrite: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }

            foreach (var name in new[] { "logs", "uploads-tmp", "root_share" })
            {
                var source = Path.Combine(baseDir, name);
                if (!Directory.Exists(source)) continue;
                try { Directory.Move(source, Get(name)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
