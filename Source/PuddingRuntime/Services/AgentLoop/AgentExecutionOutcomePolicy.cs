using System.Text.RegularExpressions;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>
/// Centralizes the compatibility heuristic that turns a nominally successful
/// execution into a failure when its final reply only explains a tool failure.
/// Structured, contract-complete delegated reports are authoritative and must
/// not be reclassified because their evidence happens to contain words such as
/// <c>Failed</c> or <c>timed out</c>.
/// </summary>
internal static partial class AgentExecutionOutcomePolicy
{
    internal static bool ShouldDowngradeSuccessfulExecution(
        bool currentlySuccessful,
        int toolFailureCount,
        int trailingToolFailureCount,
        string? finalReply) =>
        currentlySuccessful
        && toolFailureCount > 0
        && !string.IsNullOrWhiteSpace(finalReply)
        && (trailingToolFailureCount > 0
            ? FailureStatement().IsMatch(finalReply.Trim())
            : FinalFailureVerdict().IsMatch(finalReply.Trim()))
        && !CanonicalWorkReport.TryValidate(finalReply, out _);

    // A successful follow-up can be a diagnostic. An explicit final verdict about
    // the task still matters, while an earlier command failure in a report does not.
    [GeneratedRegex(@"(?:^|[.!?。！？\n]\s*)(?:" +
        @"(?:the )?(?:execution|task) failed(?: (?:because|due to) [^.!?。！？\n;；,，]+)?" +
        @"|(?:执行|任务)失败(?:[:：][^.!?。！？\n;；,，]+)?|failed)[.!。！]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FinalFailureVerdict();

    // Bare status words count only as a standalone verdict. In prose, require an
    // explicit failure statement so enum names and test-run counters remain evidence.
    [GeneratedRegex(@"(?:\b(?:execution|command|tool|task|request|operation|build)\s+(?:failed|timed out)\b" +
        @"|\bfailed to\s+\w+|(?:执行|运行|任务|请求|命令|工具)失败)(?![ \t]*[:：=]?[ \t]*0\b)" +
        @"|^(?:failed|timed out|失败)(?:[.!。！]?$|[：:][ \t]*[^\s\d])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FailureStatement();
}
