using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using System.Text.Json;

namespace PuddingRuntime.Services;

internal sealed class TurnJournal(AgentTurnOrchestrator services)
{
    internal void TryEnqueueStreamJsonl(
        RuntimeDispatchRequest request,
        string agentInstanceId,
        string assistantReply,
        TokenUsageDto? usage)
    {
        // P0-4f-3: CoordinatorCanonical 时 Runtime 只产流，不写 JSONL 旧流快照。
        if (request.OutputOwnership == TurnOutputOwnership.CoordinatorCanonical)
            return;

        if (services._jsonlSessionWriter is null)
            return;

        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var timestampPrefix = now.ToString("x");
            var userMessageId = $"{timestampPrefix}-{Guid.NewGuid().ToString("N")[..8]}";

            services._jsonlSessionWriter.Enqueue(request.SessionId, new PuddingCode.Services.JsonlEntry
            {
                Type = "user",
                MessageId = userMessageId,
                SessionId = request.SessionId,
                ParentId = null,
                Role = "user",
                ContentType = "text",
                Content = request.MessageText,
                AgentId = agentInstanceId,
                BranchType = "MAIN",
                CreatedAt = now - 1,
            });

            if (!string.IsNullOrWhiteSpace(assistantReply))
            {
                services._jsonlSessionWriter.Enqueue(request.SessionId, new PuddingCode.Services.JsonlEntry
                {
                    Type = "assistant",
                    MessageId = $"{timestampPrefix}-{Guid.NewGuid().ToString("N")[..8]}",
                    SessionId = request.SessionId,
                    ParentId = userMessageId,
                    Role = "assistant",
                    ContentType = "text",
                    Content = assistantReply,
                    UsageJson = usage is not null ? JsonSerializer.Serialize(usage) : null,
                    AgentId = agentInstanceId,
                    BranchType = "MAIN",
                    CreatedAt = now,
                });
            }
        }
        catch (Exception ex)
        {
            services._logger.LogWarning(
                ex,
                "[AgentExec] JSONL enqueue failed session={Session}",
                request.SessionId);
        }
    }

    /// <summary>央取本次 dispatch 新增的 journal turns 并转换为 DTO。</summary>
    internal IReadOnlyList<TurnStepDto> CollectNewTurnSteps(string sessionId, int startCount)
    {
        var all = services._journal.GetTurns(sessionId);
        if (all.Count <= startCount) return Array.Empty<TurnStepDto>();
        return all.Skip(startCount).Select(t => new TurnStepDto
        {
            Round          = t.Round,
            Status         = t.Status,
            MessageSummary = t.MessageSummary,
            ToolName       = t.ToolName,
            ToolArgs       = t.ToolArgs,
            ToolSuccess    = t.ToolSuccess,
            ToolError      = t.ToolError,
            DurationMs     = t.CompletedAt.HasValue
                ? (long)(t.CompletedAt.Value - t.StartedAt).TotalMilliseconds
                : null,
        }).ToList();
    }

    /// <summary>
    /// 潜意识任务兜底触发：当 Hook 管线未注册时，直接在执行服务末尾投递后台任务。
    /// 该路径为 fire-and-forget，不阻塞 SSE/主循环。
    /// </summary>
    internal void TryEnqueueSubconsciousConsolidationFallback(
        RuntimeDispatchRequest request,
        string agentInstanceId,
        string reply)
    {
        if (!services._enableLegacyAgentExecutionFallback || services._hasSubconsciousHook || services._subconsciousJobChannel is null)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                var job = new ConsolidationJob
                {
                    SessionId = request.SessionId,
                    WorkspaceId = request.WorkspaceId,
                    AgentId = agentInstanceId,
                    AgentTemplateId = request.AgentTemplateId,
                    LastUserMessage = request.MessageText,
                    LastAssistantReply = reply,
                };

                services._subconsciousJobChannel.Writer.TryWrite(job);
            }
            catch (Exception ex)
            {
                services._logger.LogDebug(
                    ex,
                    "[Subconscious] Fallback enqueue ignored session={Session}",
                    request.SessionId);
            }
        });
    }
}
