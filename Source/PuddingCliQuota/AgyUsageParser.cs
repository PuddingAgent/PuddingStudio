using System.Globalization;
using System.Text.RegularExpressions;

namespace PuddingCliQuota;

/// <summary><c>agy usage</c> 输出解析结果。</summary>
public sealed record AgyUsageParseResult(
    bool Success,
    IReadOnlyList<CliQuotaModelGroup> Groups,
    string? Error
)
{
    public static AgyUsageParseResult Ok(IReadOnlyList<CliQuotaModelGroup> groups) =>
        new(true, groups, null);

    public static AgyUsageParseResult Fail(string error) =>
        new(false, [], error);
}

/// <summary>
/// <c>agy usage</c> tab 分隔输出纯函数解析器。
/// <para>
/// 典型输出：
/// <code>
/// Gemini Models\tWeekly Limit Remaining\t11%\t2026-12-21T06:03:56Z
/// Gemini Models\tFive Hour Limit Remaining\t22%\t2026-12-19T06:50:33Z
/// Claude and GPT models\tWeekly Limit Remaining\t0%\t2026-12-24T13:47:59Z
/// Claude and GPT models\tFive Hour Limit Remaining\tdisabled
/// </code>
/// </para>
/// </summary>
public static partial class AgyUsageParser
{
    public const string WindowWeekly = "weekly";
    public const string WindowFiveHour = "five_hour";
    public const string WindowOther = "other";

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();

    public static AgyUsageParseResult Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return AgyUsageParseResult.Fail("agy usage 输出为空，未获取到额度数据。");

        var cleaned = AnsiEscapeRegex().Replace(stdout, string.Empty);
        var lines = cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        var groupOrder = new List<string>();
        var groupNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var groupLimits = new Dictionary<string, List<CliQuotaLimitEntry>>(StringComparer.OrdinalIgnoreCase);

        var lineNumber = 0;
        foreach (var rawLine in lines)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(rawLine))
                continue;

            var columns = rawLine.Split('\t');
            if (columns.Length < 3)
            {
                return AgyUsageParseResult.Fail(
                    $"agy usage 第 {lineNumber} 行格式异常（期望 tab 分隔至少 3 列，实际 {columns.Length} 列）。");
            }

            var groupName = columns[0].Trim();
            var window = columns[1].Trim();
            var valueText = columns[2].Trim();
            var resetText = columns.Length >= 4 ? columns[3].Trim() : string.Empty;

            if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(window) || string.IsNullOrEmpty(valueText))
            {
                return AgyUsageParseResult.Fail(
                    $"agy usage 第 {lineNumber} 行存在空白字段，无法解析。");
            }

            var windowKind = ClassifyWindow(window);
            CliQuotaLimitEntry entry;

            if (string.Equals(valueText, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                entry = new CliQuotaLimitEntry(
                    Window: window,
                    WindowKind: windowKind,
                    RemainingPercent: null,
                    IsDisabled: true,
                    ResetAtUtc: null);
            }
            else
            {
                if (!TryParsePercent(valueText, out var percent))
                {
                    return AgyUsageParseResult.Fail(
                        $"agy usage 第 {lineNumber} 行剩余百分比无效：'{valueText}'。");
                }

                DateTimeOffset? resetAtUtc = null;
                if (!string.IsNullOrEmpty(resetText))
                {
                    if (!DateTimeOffset.TryParse(
                            resetText,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var parsedReset))
                    {
                        return AgyUsageParseResult.Fail(
                            $"agy usage 第 {lineNumber} 行重置时间无效：'{resetText}'。");
                    }
                    resetAtUtc = parsedReset;
                }

                entry = new CliQuotaLimitEntry(
                    Window: window,
                    WindowKind: windowKind,
                    RemainingPercent: percent,
                    IsDisabled: false,
                    ResetAtUtc: resetAtUtc);
            }

            if (!groupLimits.TryGetValue(groupName, out var list))
            {
                list = [];
                groupLimits[groupName] = list;
                groupNames[groupName] = groupName;
                groupOrder.Add(groupName);
            }

            list.Add(entry);
        }

        if (groupOrder.Count == 0)
            return AgyUsageParseResult.Fail("agy usage 未返回任何有效额度行。");

        var groups = groupOrder
            .Select(key => new CliQuotaModelGroup(groupNames[key], groupLimits[key]))
            .ToArray();

        return AgyUsageParseResult.Ok(groups);
    }

    internal static string ClassifyWindow(string window)
    {
        if (window.Contains("weekly", StringComparison.OrdinalIgnoreCase))
            return WindowWeekly;
        if (window.Contains("five hour", StringComparison.OrdinalIgnoreCase)
            || window.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || window.Contains("5-hour", StringComparison.OrdinalIgnoreCase))
            return WindowFiveHour;
        return WindowOther;
    }

    private static bool TryParsePercent(string value, out int percent)
    {
        percent = 0;
        if (!value.EndsWith('%'))
            return false;

        var numberPart = value[..^1].Trim();
        if (!int.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return false;

        if (parsed is < 0 or > 100)
            return false;

        percent = parsed;
        return true;
    }
}
