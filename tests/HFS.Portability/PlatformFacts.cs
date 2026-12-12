using System.Runtime.InteropServices;

namespace HFS.Portability;

/// <summary>
/// 本机的文件系统能力实测。
/// <para>
/// 为什么不用 <c>RuntimeInformation.IsOSPlatform</c> 猜：真正决定 HTTP 行为的是文件系统，
/// 不是内核。macOS 可以挂大小写敏感的 APFS，Windows 也能挂大小写敏感的目录卷，
/// Linux 跑在 NTFS 上也不稀奇。猜错一次，断言就会把"正确实现"判成失败。
/// 所以这里逐项**实际去创建**，用结果当期望值。
/// </para>
/// </summary>
internal sealed class PlatformFacts
{
    public required string OsDescription { get; init; }
    public required string RuntimeVersion { get; init; }
    public required string Architecture { get; init; }
    public required string Separator { get; init; }

    /// <summary>同名不同大小写是否指向同一个文件</summary>
    public required bool CaseInsensitive { get; init; }

    /// <summary>是否为 Windows 保留设备名（CON / NUL ...）。Windows 上创建会打到设备上</summary>
    public required bool ReservedNameCreatable { get; init; }

    /// <summary>文件名里能不能带冒号（POSIX 可以，Windows 不行）</summary>
    public required bool ColonAllowed { get; init; }

    /// <summary>超过 260 字符的路径能不能落盘（Windows 取决于长路径策略）</summary>
    public required bool LongPathAllowed { get; init; }

    /// <summary>能不能创建符号链接（Windows 需要开发者模式或管理员）</summary>
    public required bool SymlinkAllowed { get; init; }

    public string ShortName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos"
        : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
        : "unknown";

    public IReadOnlyDictionary<string, string> Describe() => new Dictionary<string, string>
    {
        ["平台"] = OsDescription,
        ["标识"] = ShortName,
        ["架构"] = Architecture,
        ["运行时"] = ".NET " + RuntimeVersion,
        ["路径分隔符"] = Separator == "\\" ? "\\ (Windows)" : "/ (POSIX)",
        ["大小写"] = CaseInsensitive ? "不敏感（Case.txt 与 case.txt 同一文件）" : "敏感（两个不同文件）",
        ["CON/NUL 设备名"] = ReservedNameCreatable ? "可直接创建" : "被系统占用，不能创建",
        ["文件名含冒号"] = ColonAllowed ? "允许" : "不允许",
        ["超长路径 (>260)"] = LongPathAllowed ? "允许" : "不允许",
        ["符号链接"] = SymlinkAllowed ? "允许" : "不允许（权限不足）",
    };

    public static PlatformFacts Measure(string probeDirectory)
    {
        Directory.CreateDirectory(probeDirectory);

        // 每项都在**独立子目录**里做：某个探针失败（比如 CON 建不出来）不能污染其他探针的结论
        return new PlatformFacts
        {
            OsDescription = RuntimeInformation.OSDescription,
            RuntimeVersion = Environment.Version.ToString(),
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            Separator = Path.DirectorySeparatorChar.ToString(),
            CaseInsensitive = MeasureCaseInsensitive(Path.Combine(probeDirectory, "case")),
            ReservedNameCreatable = CanCreateFile(Path.Combine(probeDirectory, "device"), "CON.txt"),
            ColonAllowed = CanCreateFile(Path.Combine(probeDirectory, "colon"), "a:b.txt"),
            LongPathAllowed = CanCreateLongPath(Path.Combine(probeDirectory, "long")),
            SymlinkAllowed = CanCreateSymlink(Path.Combine(probeDirectory, "link")),
        };
    }

    private static bool MeasureCaseInsensitive(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var lower = Path.Combine(directory, "caseprobe.txt");
            File.WriteAllText(lower, "x");
            return File.Exists(Path.Combine(directory, "CASEPROBE.TXT"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 判断不了就按"敏感"处理：宁可让断言要求更严格，也不要放过一个真差异
            return false;
        }
    }

    private static bool CanCreateFile(string directory, string name)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name), "x");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool CanCreateLongPath(string directory)
    {
        try
        {
            var path = directory;
            // 每层 20 字符，凑到 300+：超过 Windows 的历史 260 上限
            for (var i = 0; i < 16; i++) path = Path.Combine(path, "0123456789abcdefghij");
            Directory.CreateDirectory(path);
            return Directory.Exists(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                                      or PathTooLongException)
        {
            return false;
        }
    }

    private static bool CanCreateSymlink(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "target.txt");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(Path.Combine(directory, "alias.txt"), target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                                      or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
