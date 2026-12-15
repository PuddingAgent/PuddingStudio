using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingRuntime.Services.Skills;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>Installs a model-only request projection for this execution.</summary>
public sealed class ModelCostFeedbackHook(ILogger<ModelCostFeedbackHook> logger,
    ContextUsageSnapshotStore? snapshots = null, PuddingDataPaths? paths = null) : IAgentLoopHook
{
    public const string EnabledKey = "AgentLoop:CostFeedback:Enabled";

    public async Task OnLoopStartAsync(AgentLoopContext context, CancellationToken ct = default)
    {
        context.CostFeedback = new(context, logger, snapshots, paths);
        await context.CostFeedback.Work.OpenAsync(ct);
    }

    public Task<SkillResult> OnToolResultTransformingAsync(AgentLoopContext context, int round, string toolName,
        string argsJson, SkillResult result, CancellationToken ct = default) =>
        context.CostFeedback?.Work.ObserveAsync(toolName, argsJson, result, ct) ?? Task.FromResult(result);
}

internal sealed class ModelCostFeedback(AgentLoopContext context, ILogger logger, ContextUsageSnapshotStore? snapshots, PuddingDataPaths? paths = null)
{
    internal WorkingContext Work { get; } = new(context, logger, paths);
    private long? previousInput;
    private int? cache;
    private bool cacheDrop;

    private sealed record ToolStep(TimeSpan Elapsed, TokenUsageDto? Delegated);
    private sealed record Annotation(ChatMessage Original, string? Footer);
    private readonly ConditionalWeakTable<ChatMessage, ToolStep> tools = new();
    private List<Annotation> committed = [], pending = [];
    private string? lastRound;
    private long inputEstimate;
    private readonly long started = Stopwatch.GetTimestamp();
    private TimeSpan providerTime;
    private string? elapsedSample;
    private string? committedCheckpoint, pendingCheckpoint;
    private int completedRounds;

    public void RecordTool(ChatMessage message, TimeSpan elapsed, TokenUsageDto? delegated) =>
        tools.AddOrUpdate(message, new(elapsed, delegated));

    // Commit only successful attempts. A retry prepares again from the same clean input.
    public void CompleteRound(TimeSpan elapsed, TokenUsageDto? usage, Func<int> estimateOutput)
    {
        committed = pending;
        committedCheckpoint = pendingCheckpoint;
        completedRounds++;
        providerTime += elapsed;
        elapsedSample = null;
        try
        {
            previousInput = inputEstimate;
            int? hit = usage?.PromptTokens is > 0 and var prompt && usage.PromptCacheHitTokens is >= 0 and var cached
                && cached <= prompt ? (int)Math.Round(100d * cached / prompt) : null;
            cacheDrop = usage?.PromptTokens >= 4096 && cache - hit >= 30;
            cache = hit;
            var total = usage?.GetReportedTotal();
            var cost = total ?? ((usage?.PromptTokens is >= 0 and var input ? input : inputEstimate) +
                (usage?.CompletionTokens is >= 0 and var output ? output : estimateOutput()));
            lastRound = $"[llm {Duration(elapsed)} {(total.HasValue ? "" : "~")}{Tokens(cost)}t]";
        }
        catch (Exception ex)
        {
            lastRound = null;
            logger.LogDebug(ex, "Skipped model round cost feedback");
        }
    }

    public List<ChatMessage> Prepare(List<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> definitions,
        string? modelId, ContextUsageSnapshot? snapshot, RuntimeDispatchRequest request)
    {
        pending = [];
        if (messages.Count == 0) return messages;
        try
        {
            snapshot ??= (snapshots ?? new ContextUsageSnapshotStore()).MeasureLlmRequest(
                context.SessionId, messages, definitions, modelId, request.LlmConfig?.Protocol ?? request.CallerLlmSnapshot?.Protocol);
            inputEstimate = snapshot.UsedTokens;
            pendingCheckpoint = messages.LastOrDefault(m => m.IsContextSummary ||
                (m.Role != ChatRole.Tool && m.Content?.Contains(ContextSummaryMarkers.WarmPrefixCheckpoint, StringComparison.Ordinal) == true))?.Content;
            var recovered = pendingCheckpoint is not null && pendingCheckpoint != committedCheckpoint;
            elapsedSample ??= Duration(Stopwatch.GetElapsedTime(started));
            var projected = new List<ChatMessage>(messages.Count);
            var annotations = new List<Annotation>(messages.Count);
            long extra = 0;
            var commonPrefix = true;
            var observations = new ObservationProjection();
            for (var i = 0; i < messages.Count; i++)
            {
                var original = messages[i];
                var message = original;
                if (observations.Observe(original) is { } brief)
                {
                    message = original with { Content = brief };
                    extra += ContextUsageSnapshotStore.CountTokens(brief, modelId)
                        - ContextUsageSnapshotStore.CountTokens(original.Content, modelId);
                }
                commonPrefix &= i < committed.Count && committed[i].Original == original;
                var footer = commonPrefix && i != messages.Count - 1 ? committed[i].Footer : null;
                if (footer == null && tools.TryGetValue(original, out var tool))
                {
                    var size = message.ContentParts is { Count: > 0 } parts
                        ? parts.OfType<LlmTextPart>().Sum(p => ContextUsageSnapshotStore.CountTokens(p.Text, modelId))
                        : ContextUsageSnapshotStore.CountTokens(message.Content, modelId);
                    var child = tool.Delegated?.GetReportedTotal();
                    footer = $"[{Duration(tool.Elapsed)} +{Tokens(size)}t{(child.HasValue ? $" child {Tokens(child.Value)}t" : "")}]";
                }
                if (i == messages.Count - 1)
                {
                    var stage = lastRound;
                    if (stage == null && request.ReturnedStage is { } childStage)
                    {
                        var childCost = childStage.Tokens.HasValue ? $" {Tokens(childStage.Tokens.Value)}t" : "";
                        stage = $"[child {Duration(TimeSpan.FromMilliseconds(childStage.ElapsedMs))}{childCost}]";
                    }
                    if (stage != null) footer = footer == null ? stage : $"{footer} {stage}";
                    var preceding = footer == null ? 0 : ContextUsageSnapshotStore.CountTokens("\n" + footer, modelId);
                    var used = snapshot.UsedTokens + (long)Math.Ceiling((extra + preceding) * snapshot.PromptCalibrationRatio);
                    var ctx = context.EffectiveInputLimit is > 0 and < int.MaxValue and var cap
                        ? $"{Math.Round(100d * used / cap, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%"
                        : $"{Tokens(used)}t";
                    footer = footer == null ? $"[ctx {ctx}]" : $"{footer} [ctx {ctx}]";
                    var capacity = context.EffectiveInputLimit is > 0 and < int.MaxValue and var ceiling
                        ? "/" + Tokens(ceiling) : "";
                    footer += $"[约{Tokens(used)}{capacity}t 本轮累计{elapsedSample} 模型{Duration(providerTime)}]";
                    footer += $"[R{completedRounds + 1} 工具{definitions.Count}";
                    if (previousInput is long previous)
                    {
                        var growth = used - previous;
                        footer += $" {(growth >= 0 ? "+" : "-")}{Tokens(Math.Abs(growth))}t";
                        if (growth >= 8192) footer += " 增长快，按需分页";
                    }
                    if (cache.HasValue) footer += $" 前轮缓存{cache}%{(cacheDrop ? "↓检查前缀" : "")}";
                    if (Work.Progress != null) footer += $" 目标{Work.Progress}";
                    if (Work.Failures >= 2) footer += $" 连败{Work.Failures}，先诊断";
                    footer += "]";
                    if (completedRounds == 0 || recovered)
                    {
                        var cold = !recovered && messages.Count(m => m.Role != ChatRole.System) == 1;
                        var stageName = recovered ? "压缩恢复" : cold ? "冷启" : "续接";
                        footer += $"[{stageName} 预置目标15kt 系统{Tokens(snapshot.SystemMessageTokens)} 工具{Tokens(snapshot.ToolDefinitionTokens)} 消息{Tokens(snapshot.HistoryMessageTokens)}t]";
                        if (recovered || context.HistoryRestored)
                            footer += Work.Recovery();
                        if (recovered)
                            footer += " 按交接核对目标、决策、已验证结果、阻塞和下一步；缺证据先查来源，不重复已完成操作。";
                    }
                }
                annotations.Add(new(original, footer));
                if (footer == null) { projected.Add(message); continue; }
                extra += ContextUsageSnapshotStore.CountTokens("\n" + footer, modelId);
                if (message.Role is ChatRole.User or ChatRole.Tool)
                {
                    projected.Add(message with
                    {
                        Content = message.Content + "\n" + footer,
                        ContentParts = message.ContentParts is { Count: > 0 } existing
                            ? [.. existing, new LlmTextPart(footer)] : message.ContentParts
                    });
                }
                else
                {
                    projected.Add(message);
                    if (message.ToolCalls is { Count: > 0 }) return messages;
                    projected.Add(new(ChatRole.User, footer));
                    extra += 4;
                }
            }
            // Guidance may never turn a valid invocation into a local budget rejection.
            var estimated = snapshot.UsedTokens + (long)Math.Ceiling(extra * snapshot.PromptCalibrationRatio);
            if (context.EffectiveInputLimit is > 0 and var limit && estimated > limit ||
                LlmRequestTextBudget.Exceeds(request, projected, definitions)) return messages;
            inputEstimate = estimated;
            pending = annotations;
            context.Audit?.CostFeedback();
            return projected;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Skipped model request cost feedback");
            return messages;
        }
    }

    private static string Duration(TimeSpan value) => value.TotalSeconds < 1
        ? FormattableString.Invariant($"{value.TotalMilliseconds:0}ms")
        : FormattableString.Invariant($"{value.TotalSeconds:0.#}s");

    private static string Tokens(long value) => value < 1000 ? value.ToString(CultureInfo.InvariantCulture)
        : FormattableString.Invariant($"{value / 1000d:0.#}k");
}
