using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HFS.Portability;

internal enum CheckStatus
{
    /// <summary>平台无关的行为，三平台必须同样通过</summary>
    Pass,

    /// <summary>平台确有差异，已按该平台的实测能力断言，且判定通过</summary>
    Expected,

    Fail,
}

internal sealed record ProbeCheck(string Group, string Name, string Expected, string Actual, CheckStatus Status);

/// <summary>
/// 断言收集与报告输出。
/// <para>
/// 报告同时写三个地方：控制台（CI 日志里逐条可读）、markdown（贴进 GitHub job summary）、
/// json（作为 artifact 留存，便于以后写脚本比对历史）。
/// </para>
/// </summary>
internal sealed class ProbeReport
{
    private readonly List<ProbeCheck> _checks = new();
    private readonly List<(string Key, string Value)> _metrics = new();

    public PlatformFacts? Facts { get; set; }
    public string Mode { get; set; } = "http";

    public int Passed => _checks.Count(c => c.Status == CheckStatus.Pass);
    public int ExpectedDifferences => _checks.Count(c => c.Status == CheckStatus.Expected);
    public int Failed => _checks.Count(c => c.Status == CheckStatus.Fail);
    public bool Ok => _checks.Count > 0 && Failed == 0;

    /// <summary>
    /// 记一条断言。<paramref name="platformDifference"/> 为 true 表示"这一项本来就该随平台变"，
    /// 期望值是按本平台能力算出来的——通过时标成 diff 而不是 ok，报告里一眼能看出哪些是差异项。
    /// </summary>
    public bool Check(
        string group, string name, bool ok, string expected, string actual, bool platformDifference = false)
    {
        var status = !ok ? CheckStatus.Fail
            : platformDifference ? CheckStatus.Expected
            : CheckStatus.Pass;

        var check = new ProbeCheck(group, name, Clip(expected), Clip(actual), status);
        _checks.Add(check);

        Console.WriteLine(status switch
        {
            CheckStatus.Pass => $"  ok    [{group}] {name}",
            CheckStatus.Expected => $"  diff  [{group}] {name}   （本平台期望 {check.Expected}；实际 {check.Actual}）",
            _ => $"  FAIL  [{group}] {name}   期望 {check.Expected}；实际 {check.Actual}",
        });

        return ok;
    }

    /// <summary>只记录一句说明，不参与判定（比如启动告警、证书主题）</summary>
    public void Observe(string note) => Console.WriteLine("  ----  " + note);

    /// <summary>
    /// 记一条实测指标（延迟分位、GC、线程池、吞吐）。指标只进报告、不参与判定——
    /// 三平台机器的绝对性能不可比，拿它当阈值只会制造偶发红。
    /// </summary>
    public void Metric(string key, string value)
    {
        _metrics.Add((key, value));
        Console.WriteLine($"  ----  {key}：{value}");
    }

    private static string Clip(string value) =>
        value.Length <= 160 ? value : value[..157] + "...";

    // ---------------------------------------------------------------- 输出

    public void WriteConsoleSummary()
    {
        var facts = Facts;
        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine($"  平台    : {facts?.OsDescription ?? "unknown"} ({facts?.ShortName})");
        Console.WriteLine($"  模式    : {Mode}");
        Console.WriteLine($"  断言    : {_checks.Count}  通过 {Passed}  平台预期差异 {ExpectedDifferences}  失败 {Failed}");
        Console.WriteLine($"  结论    : {(Ok ? "PASS" : "FAIL")}");
        Console.WriteLine("============================================================");
    }

    public string ToMarkdown()
    {
        var facts = Facts;
        var builder = new StringBuilder();

        builder.AppendLine($"## 跨平台一致性 · `{facts?.ShortName ?? "unknown"}` / {Mode}");
        builder.AppendLine();
        builder.AppendLine(Ok
            ? $"**结论：PASS** — {_checks.Count} 条断言全绿（其中 {ExpectedDifferences} 条为平台预期差异，已按本平台能力判定）"
            : $"**结论：FAIL** — {Failed} 条断言失败（共 {_checks.Count} 条）");
        builder.AppendLine();

        builder.AppendLine("| 平台事实 | 实测值 |");
        builder.AppendLine("| --- | --- |");
        if (facts != null)
        {
            foreach (var (key, value) in facts.Describe())
                builder.AppendLine($"| {Escape(key)} | {Escape(value)} |");
            builder.AppendLine();
            builder.AppendLine(
                "> 上述事实是用 .NET 的文件 API 实测出来的，也就是**服务端实际会遇到的视角**。" +
                "个别项与系统自带的图形/命令行工具不一致（例如 Windows 上的 `CON`），已在对应行注明。");
        }

        if (_metrics.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("| 实测指标 | 数值 |");
            builder.AppendLine("| --- | --- |");
            foreach (var (key, value) in _metrics)
                builder.AppendLine($"| {Escape(key)} | {Escape(value)} |");
            builder.AppendLine();
            builder.AppendLine("> 指标只作记录、不参与判定：不同平台的绝对性能不可比，紧阈值只会制造偶发红。");
        }

        builder.AppendLine();
        builder.AppendLine("| 组 | 检查项 | 期望 | 实际 | 结果 |");        builder.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var check in _checks)
        {
            var result = check.Status switch
            {
                CheckStatus.Pass => "✅",
                CheckStatus.Expected => "⚠️ 预期差异",
                _ => "❌",
            };
            builder.AppendLine(
                $"| {Escape(check.Group)} | {Escape(check.Name)} | {Escape(check.Expected)} | {Escape(check.Actual)} | {result} |");
        }

        return builder.ToString();
    }

    public void WriteMarkdown(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToMarkdown(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public void AppendToStepSummary(string path)
    {
        // GitHub 的 job summary 是逐 job 追加的文件；三个 OS 各写一段，最终合成一张对照表
        File.AppendAllText(path, ToMarkdown() + Environment.NewLine);
    }

    public void WriteJson(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = new
        {
            platform = Facts?.ShortName,
            osDescription = Facts?.OsDescription,
            runtime = Facts?.RuntimeVersion,
            architecture = Facts?.Architecture,
            mode = Mode,
            passed = Passed,
            expectedDifferences = ExpectedDifferences,
            failed = Failed,
            ok = Ok,
            facts = Facts?.Describe(),
            metrics = _metrics.ToDictionary(m => m.Key, m => m.Value),
            checks = _checks.Select(c => new
            {
                group = c.Group,
                name = c.Name,
                expected = c.Expected,
                actual = c.Actual,
                status = c.Status.ToString(),
            }),
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    private static string Escape(string value) =>
        value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
