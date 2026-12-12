using System.Text;
using HFS.Portability;

// 跨平台一致性探针的入口。
//
// 用法：dotnet run --project tests/HFS.Portability -- http
//       dotnet run --project tests/HFS.Portability -- https
//
// 两种模式为什么分成两个进程：证书/监听地址是"装配期只算一次"的东西
// （HfsPaths、JwtKeyProvider 都有进程级静态状态），在同一个进程里来回切换
// 测到的会是被前一次污染的配置，而不是真实行为。

// Windows 控制台默认是本地代码页（中文机器上是 GBK），UTF-8 输出会变乱码；
// Unix 终端本来就是 UTF-8，动它反而可能在某些环境下抛 PlatformNotSupported。
if (OperatingSystem.IsWindows()) Console.OutputEncoding = Encoding.UTF8;

var mode = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "http";
if (mode is not ("http" or "https"))
{
    Console.Error.WriteLine($"未知模式：{mode}（只支持 http / https）");
    return 2;
}

var reportDirectory = Environment.GetEnvironmentVariable("HFS_REPORT_DIR");
if (string.IsNullOrWhiteSpace(reportDirectory))
    reportDirectory = Path.Combine(AppContext.BaseDirectory, "portability-report");

var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
var workDirectory = Path.Combine(
    Path.GetTempPath(), $"hfs-portability-{mode}-{stamp}-{Environment.ProcessId}");
var shareDirectory = Path.Combine(workDirectory, "share");
var dataDirectory = Path.Combine(workDirectory, "data");

Directory.CreateDirectory(shareDirectory);
Directory.CreateDirectory(dataDirectory);

var facts = PlatformFacts.Measure(Path.Combine(workDirectory, "platform"));
var report = new ProbeReport { Facts = facts, Mode = mode };

Console.WriteLine($"平台：{facts.OsDescription}（{facts.ShortName}/{facts.Architecture}）· .NET {facts.RuntimeVersion}");
Console.WriteLine($"工作目录：{workDirectory}");
Console.WriteLine(new string('-', 64));

var exitCode = 1;
try
{
    await using (var server = await ServerHarness.StartAsync(mode == "https", workDirectory, shareDirectory, dataDirectory))
    {
        Console.WriteLine($"监听：{server.BaseUrl}（{string.Join(", ", server.Urls)}）");
        Console.WriteLine();

        if (mode == "https") await Checks.RunHttpsAsync(server, facts, report);
        else await Checks.RunHttpAsync(server, facts, report);
    }

    report.WriteConsoleSummary();

    var name = facts.ShortName;
    Directory.CreateDirectory(reportDirectory);
    var markdown = Path.Combine(reportDirectory, $"report-{name}-{mode}.md");
    report.WriteMarkdown(markdown);
    report.WriteJson(Path.Combine(reportDirectory, $"report-{name}-{mode}.json"));

    // GitHub 的 job summary 就是一个文件，三个 OS 各追加一段，最终合成一张对照表。
    // 放在探针里写而不是在 workflow 里用 shell 拼：Windows 跑手是 PowerShell、
    // 另外两个是 bash，同一条命令得写两遍，且换行符处理不一致。
    var stepSummary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
    if (!string.IsNullOrWhiteSpace(stepSummary)) report.AppendToStepSummary(stepSummary);

    Console.WriteLine($"报告：{markdown}");
    exitCode = report.Ok ? 0 : 1;
}
catch (Exception e)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine("探针自身异常（不是断言失败，是环境或装配问题）：");
    Console.Error.WriteLine(e);
    exitCode = 1;
}

// 默认清掉临时目录；排查时用 HFS_KEEP_WORKDIR=1 保留现场
if (Environment.GetEnvironmentVariable("HFS_KEEP_WORKDIR") != "1")
{
    try { Directory.Delete(workDirectory, recursive: true); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 有句柄没放，留给系统清 */ }
}
else
{
    Console.WriteLine($"保留工作目录：{workDirectory}");
}

return exitCode;
