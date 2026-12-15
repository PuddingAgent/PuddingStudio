using System.Globalization;
using System.Text;
using System.Text.Json;
using PuddingHarnessAudit;

Console.OutputEncoding = new UTF8Encoding(false);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string help = "harness-audit <遥测目录或 JSONL 文件> [--json] [--days N] [--models A B | --versions A B]";
if (args.Length == 0 || args[0] == "--help")
{
    Console.WriteLine(help);
    return args.Length == 0 ? 2 : 0;
}

bool json = false;
int days = 7;
(bool Models, string A, string B)? comparison = null;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--json": json = true; break;
        case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], out days) && days > 0:
            i++;
            break;
        case "--models" or "--versions" when i + 2 < args.Length && comparison == null && args[i + 1] != args[i + 2]:
            comparison = (args[i] == "--models", args[i + 1], args[i + 2]);
            i += 2;
            break;
        default:
            Console.Error.WriteLine(help);
            return 2;
    }
}

try
{
    var path = args[0];
    string[] files = Directory.Exists(path) ? Directory.GetFiles(path, "harness-????-??-??.jsonl") : [path];
    var turns = new List<HarnessTurn>();
    int skipped = 0;
    foreach (var file in files.Order(StringComparer.Ordinal))
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            if (HarnessTurn.ParseLine(line) is { } t) turns.Add(t);
            else skipped++;
        }
    }
    if (turns.Count == 0)
    {
        Console.Error.WriteLine($"没有可分析的记录，跳过 {skipped} 行。请检查文件、版本和采集日期。");
        return 1;
    }
    var report = HarnessAnalyzer.Analyze(turns, new(QuietDays: days), skipped);
    if (comparison is { } c)
    {
        var pairs = HarnessAnalyzer.Compare(report.Groups, c.Models, c.A, c.B);
        if (pairs.Length == 0)
        {
            Console.Error.WriteLine("未找到可比样本。请确认服务商和另一项版本条件相同。");
            return 1;
        }
        report = report with { Comparisons = pairs };
    }

    if (json) Console.WriteLine(JsonSerializer.Serialize(report, HarnessTurn.Json));
    else Render(report);
    return 0;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine($"读取失败，请检查路径和权限（{e.GetType().Name}）。");
    return 1;
}

static void Render(AuditReport report)
{
    static string Safe(string s) => System.Net.WebUtility.HtmlEncode(s).Replace("|", "&#124;")
        .ReplaceLineEndings(" ").Replace("[", "&#91;").Replace("]", "&#93;");
    static string Id(Cohort k) => Safe($"{k.ProviderId} / {k.ModelId} / {k.HarnessVersion}");
    static string Percent(double? n) => n?.ToString("P1") ?? "未采集";
    static string Row(string name, Metrics m) =>
        $"| {name} | {m.Turns} | {m.MeanRounds:F2} | {Percent(m.HarnessTax)} | {Percent(m.SpillRate)} | {Percent(m.CacheHitRatio)} | {Percent(m.ToolFailureRate)} | {Percent(m.SteeringRate)} | {Percent(m.RetryRate)} |";
    const string table = "| 服务商 / 模型 / Harness | 回合 | 平均轮数 | 本地耗时占比 | 截断率 | 缓存命中率 | 工具失败率 | 插话率 | 重试率 |\n|---|---:|---:|---:|---:|---:|---:|---:|---:|";
    Console.WriteLine($"# Harness 体检报告\n\n有效回合 {report.Groups.Sum(g => g.Metrics.Turns)}，跳过 {report.SkippedLines} 行。\n");
    foreach (var pair in report.Comparisons)
    {
        Console.WriteLine($"## ModelVersionDiff\n\n{table}");
        Console.WriteLine(Row("A · " + Id(pair.A), pair.Baseline));
        Console.WriteLine(Row("B · " + Id(pair.B), pair.Candidate) + "\n");
    }
    Console.WriteLine($"## 分组概览\n\n{table}");
    foreach (var group in report.Groups) Console.WriteLine(Row(Id(group.Key), group.Metrics));
    foreach (var group in report.Groups.Where(g => g.Findings.Length > 0))
    {
        Console.WriteLine($"\n### {Id(group.Key)}\n");
        foreach (var f in group.Findings)
            Console.WriteLine($"- **{f.Detector}** {Safe(f.Subject)}（{f.Hits}/{f.Samples}）{Safe(f.Conclusion)}");
    }
}
