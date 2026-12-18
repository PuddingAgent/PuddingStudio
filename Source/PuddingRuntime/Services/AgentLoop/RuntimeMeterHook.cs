using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Platform;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>
/// 客观运行时状态栏 Hook：复用现有遥测源，在非控制面工具结果末尾追加一行
/// <c>[meter] ctx=... cache=... cost=... elapsed=...</c>。
/// <para>
/// 硬约束：只改 <see cref="SkillResult.Output"/>、JSON 安全、缺字段直接省略不填假值、
/// 排除结构化控制面工具、任何异常静默返回原结果。
/// </para>
/// </summary>
public sealed class RuntimeMeterHook(ContextUsageSnapshotStore? snapshots = null) : IAgentLoopHook
{
    private const int MaxJsonPayloadLength = 64 * 1024;
    private const string MeterJsonProperty = "_meter";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 控制面 / 目录 / 协议 / PID 类工具不注入状态栏，避免干扰下游解析或协议契约。
    /// </summary>
    private static readonly HashSet<string> ExcludedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "search_tools",
        "agent_skill",
        "skill_hub",
        "context_handoff",
        "compact_session",
        "terminal_execute",
        "terminal_cancel",
        "terminal_input",
        "request_tool_approval",
        "list_tool_approvals",
        "classifier_status",
        "task_goal_start",
        "bootstrap_reboot",
        "subconscious_trigger",
        "sleep",
    };

    public Task<SkillResult> OnToolResultTransformingAsync(
        AgentLoopContext context,
        int round,
        string toolName,
        string argsJson,
        SkillResult result,
        CancellationToken ct = default)
    {
        try
        {
            if (context is null || result is null || ct.IsCancellationRequested || IsControlPlaneTool(toolName))
                return Task.FromResult(result!);

            context.Audit?.Evaluated(nameof(RuntimeMeterHook) + "/transform");

            var meterLine = BuildMeterLine(context);
            if (meterLine is null)
                return Task.FromResult(result);

            var updatedOutput = AppendMeter(result.Output, meterLine);
            if (updatedOutput is null)
                return Task.FromResult(result);

            return Task.FromResult(result with { Output = updatedOutput });
        }
        catch (Exception)
        {
            return Task.FromResult(result!);
        }
    }

    internal static bool IsControlPlaneTool(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return true;

        var trimmed = toolName.Trim();
        return ExcludedTools.Contains(trimmed)
            || trimmed.StartsWith("goal_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("plugin_", StringComparison.OrdinalIgnoreCase);
    }

    private string? BuildMeterLine(AgentLoopContext context)
    {
        var parts = new List<string>(4);

        if (TryFormatContext(context) is { } ctxField)
            parts.Add(ctxField);

        if (TryFormatCache(context) is { } cacheField)
            parts.Add(cacheField);

        if (TryFormatCost(context) is { } costField)
            parts.Add(costField);

        if (TryFormatElapsed(context) is { } elapsedField)
            parts.Add(elapsedField);

        return parts.Count == 0 ? null : "[meter] " + string.Join(' ', parts);
    }

    private string? TryFormatContext(AgentLoopContext context)
    {
        try
        {
            if (snapshots is null
                || context.EffectiveInputLimit is not (> 0 and < int.MaxValue)
                || string.IsNullOrWhiteSpace(context.SessionId)
                || !snapshots.TryGet(context.SessionId, out var usage)
                || usage is null
                || usage.UsedTokens <= 0)
            {
                return null;
            }

            var limit = context.EffectiveInputLimit.Value;
            var pct = 100.0 * usage.UsedTokens / limit;
            return FormattableString.Invariant(
                $"ctx={pct:0.0}% ({FormatTokens(usage.UsedTokens)}/{FormatTokens(limit)})");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryFormatCache(AgentLoopContext context)
    {
        try
        {
            var tracker = context.UsageBudget;
            if (tracker is null || !tracker.HasCacheObservation)
                return null;

            var inputTokens = tracker.InputTokens;
            if (inputTokens <= 0)
                return null;

            var cacheHitTokens = tracker.CacheHitTokens;
            var pct = Math.Clamp(
                Math.Round(100.0 * cacheHitTokens / inputTokens, MidpointRounding.AwayFromZero),
                0,
                100);
            return FormattableString.Invariant($"cache={pct:0}%");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryFormatCost(AgentLoopContext context)
    {
        try
        {
            var tracker = context.UsageBudget;
            if (tracker is null || !tracker.HasCostObservation)
                return null;

            var cost = tracker.Cost;
            if (cost < 0m)
                return null;

            return FormattableString.Invariant($"cost=${cost:0.00}");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryFormatElapsed(AgentLoopContext context)
    {
        try
        {
            var timings = context.Timings;
            if (timings is null)
                return null;

            var elapsedMs = timings.ElapsedMs;
            if (elapsedMs < 0)
                return null;

            if (elapsedMs < 1000)
                return FormattableString.Invariant($"elapsed={elapsedMs}ms");

            var seconds = (long)Math.Round(elapsedMs / 1000.0, MidpointRounding.AwayFromZero);
            return FormattableString.Invariant($"elapsed={seconds}s");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatTokens(long tokens)
    {
        if (tokens < 1000)
            return tokens.ToString(CultureInfo.InvariantCulture);

        var k = (long)Math.Round(tokens / 1000.0, MidpointRounding.AwayFromZero);
        return FormattableString.Invariant($"{k}k");
    }

    private static string? AppendMeter(string? output, string meterLine)
    {
        var text = output ?? string.Empty;
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
        {
            if (text.Length > MaxJsonPayloadLength)
                return null;

            try
            {
                var node = JsonNode.Parse(text);
                if (node is JsonObject jsonObject)
                {
                    jsonObject[MeterJsonProperty] = meterLine;
                    return jsonObject.ToJsonString(JsonOptions);
                }

                // Do not break structured JSON arrays or primitives with trailing text.
                return null;
            }
            catch (JsonException)
            {
                // Not valid JSON (e.g. "[INFO] build succeeded"); fall through to plain text append.
            }
        }

        return text.Length == 0 ? meterLine : text + "\n" + meterLine;
    }
}
