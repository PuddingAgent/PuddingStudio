using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using System.Text.Json;

namespace PuddingRuntime.Services;

internal sealed class TurnToolProtocol(AgentTurnOrchestrator services)
{
    internal static string ExtractInput(JsonElement? args)
        => AgentToolArguments.ExtractInput(args);

    internal static IReadOnlyDictionary<string, string> ExtractParameters(JsonElement? args)
        => AgentToolArguments.ExtractParameters(args);

    /// <summary>
    /// 将流式 LLM 返回的 StreamDelta 工具调用片段累积为完整的 AccumulatedToolCall。
    /// 按 ToolCallIndex 分组，Name/Id 取自首次出现的 chunk，Arguments 逐步拼接。
    /// </summary>
    internal static void AccumulateToolCall(List<AccumulatedToolCall> list, StreamDelta delta)
    {
        var idx = delta.ToolCallIndex!.Value;
        // 扩容到所需索引
        while (list.Count <= idx)
            list.Add(new AccumulatedToolCall { Index = list.Count });

        var tc = list[idx];
        if (delta.ToolCallId is not null)
            tc.Id = delta.ToolCallId;
        if (delta.ToolCallNameDelta is not null)
            tc.Name += delta.ToolCallNameDelta;
        if (delta.ToolCallArgsDelta is not null)
            tc.Arguments += delta.ToolCallArgsDelta;
    }

    internal static string BuildTerminalExecuteToolPayload(
        string processId,
        TerminalProcessInfo? finalInfo,
        string terminalOutput,
        int nextOffset)
        => AgentToolArguments.BuildTerminalExecutePayload(
            processId,
            finalInfo,
            terminalOutput,
            nextOffset);

    /// <summary>
    /// 构建流式 context 帧——向客户端报告当前上下文层占比和系统提示摘要。
    /// </summary>
    internal object BuildStreamContextFrame(IReadOnlyList<ChatMessage> history,
        AgentTemplateDefinition? template, CapabilityPolicy? capability)
    {
        var systemMsg = history.FirstOrDefault(m => m.Role == ChatRole.System)?.Content ?? "";
        return new
        {
            messageCount = history.Count,
            systemPromptLength = systemMsg.Length,
            templateId = template?.TemplateId ?? "",
            capability = capability?.ToString() ?? "",
        };
    }

    internal static string ExtractInputFromJson(string? argumentsJson)
        => AgentToolArguments.ExtractInputFromJson(argumentsJson);

    internal static IReadOnlyDictionary<string, string> ExtractParametersFromJson(string? argumentsJson)
        => AgentToolArguments.ExtractParametersFromJson(argumentsJson);

    /// <summary>
    /// 工具结果变换链：按注册顺序串行传递，后一个 hook 看到前一个的输出。
    /// <para>
    /// 容错口径与 <see cref="FireHooksAsync"/> 一致 —— 任何 hook 抛异常或返回 null 都只跳过它、
    /// 保留当前结果，绝不中断主执行链。Hook 是「建议层」，不是「控制层」。
    /// </para>
    /// </summary>
    internal async Task<SkillResult> FireToolResultTransformersAsync(
        AgentLoopContext loopCtx, int round, string toolName, string argsJson,
        SkillResult result, CancellationToken ct)
    {
        // 整条链共用一份追加额度：否则谁都往工具输出里塞东西，没人管总量。
        var originalLength = result.Output?.Length ?? 0;

        foreach (var hook in services._hooks)
        {
            try
            {
                var transformed = await hook
                    .OnToolResultTransformingAsync(loopCtx, round, toolName, argsJson, result, ct)
                    .ConfigureAwait(false);

                if (transformed is null)
                    continue;

                var newLength = transformed.Output?.Length ?? 0;
                var overBudget = ToolResultAppendBudget.IsOverBudget(originalLength, newLength);
                loopCtx.Audit?.Transform(hook, toolName, transformed.Output != result.Output, !overBudget);
                if (overBudget)
                {
                    services._logger.LogWarning(
                        "[AgentExec] Hook {Hook} appended {Appended} chars to tool result, over the {Budget}-char chain budget; append discarded. session={Session} tool={Tool}",
                        hook.GetType().Name,
                        ToolResultAppendBudget.AppendedChars(originalLength, newLength),
                        ToolResultAppendBudget.MaxAppendedChars,
                        loopCtx.SessionId,
                        toolName);
                    break;
                }

                result = transformed;
            }
            catch (Exception ex)
            {
                services._logger.LogWarning(ex,
                    "[AgentExec] Hook {Hook} failed to transform tool result; keeping previous result.",
                    hook.GetType().Name);
            }
        }

        return result;
    }
}
