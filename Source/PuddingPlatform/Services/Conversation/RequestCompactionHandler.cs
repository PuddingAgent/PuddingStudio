using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;

namespace PuddingPlatform.Services.Conversation;

/// <summary>
/// Manual compaction application boundary.
///
/// The HTTP endpoint supplies identity and intent only. This handler owns the
/// ordered application workflow: resolve the immutable Agent runtime
/// profile, persist lifecycle facts, compact, create the successor
/// conversation, and publish the terminal fact to both conversations.
/// These stages commit independently; a failure must retain earlier committed facts.
/// </summary>
public sealed class RequestCompactionHandler(
    IAgentRuntimeProfileResolver profileResolver,
    IContextCompactionService compactionService,
    ICompactionSessionSuccessor successor,
    IConversationEventStore eventStore,
    ILogger<RequestCompactionHandler> logger,
    ICompactionHandoffJournal? journal = null) : IRequestCompactionHandler
{
    /// <summary>P0-4f-1a step6: context.compaction.* 事件的固定 producer_component（runtime 域 compaction 子系统）。</summary>
    private const string CompactionProducerComponent = "runtime.compaction";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<CompactionResult> HandleAsync(
        RequestCompactionCommand command,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.ConversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.AgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.CompactionId);

        // P0-4f: TraceId 由两个手动 /compact 入口显式赋值（HTTP Controller 创建根 Trace；
        // SystemCommandHandler 在系统命令边界创建根 Trace，入站无 trace 字段可继承）。
        // 本 Handler 只透传 command.TraceId 到 started/completed/failed/successor 生命周期事件
        // 与压缩服务调用，禁止在此生成或 fallback —— 继承与创建由入口负责并显式区分；
        // 历史 trace_id=null 原样保留，不回填。
        var phase = "resolve_profile";
        var summaryCommitted = false;
        try
        {
            var profile = await profileResolver.ResolveAsync(
                command.WorkspaceId,
                command.AgentId,
                ct);

            var compactRequest = new ContextCompactionRequest(
                command.WorkspaceId,
                command.ConversationId,
                command.AgentId,
                ContextCompactionMode.Manual,
                command.Level,
                command.Reason,
                CompactionId: command.CompactionId,
                AgentTemplateId: profile.SourceTemplateId,
                UserId: command.UserId,
                LlmConfig: profile.LlmConfig,
                CapabilityPolicy: profile.CapabilityPolicy,
                ToolDefinitions: profile.ToolDefinitions,
                SkillPackages: profile.SkillPackages)
            {
                TraceId = command.TraceId,
                CreatesSuccessor = true,
            };

            phase = "prepare_summary";
            var compacted = await compactionService.CompactAsync(compactRequest, ct);
            summaryCommitted = compacted.Outcome == ContextCompactionOutcome.Applied;
            if (!summaryCommitted)
            {
                if (compacted.Outcome == ContextCompactionOutcome.Failed)
                    throw new InvalidOperationException("Compaction preparation returned a failed outcome.");
                await AppendLifecycleEventAsync(command.ConversationId, command.WorkspaceId, command.CompactionId,
                    ConversationEventTypes.ContextCompactionSkipped,
                    new { compactionId = command.CompactionId, sessionId = command.ConversationId,
                        compaction = compacted, reason = "本次没有替换上下文，继续使用当前会话。" },
                    "skipped", command.TraceId, ct);
                // 跳过时没有 successor，但顶层 newSessionId 仍回声当前会话（前端 useCompaction 已依赖该契约）。
                // diagnostics 必须同口径，否则同一响应里两个字段互相矛盾（实测：顶层有值、diagnostics 为空）。
                var skipped = compacted.Diagnostics is null
                    ? compacted
                    : compacted with
                    {
                        Diagnostics = compacted.Diagnostics with
                        {
                            NewSessionId = command.ConversationId,
                        },
                    };
                return new CompactionResult(command.CompactionId, skipped, command.ConversationId, null);
            }
            phase = "session_handoff";
            var next = await successor.CreateAsync(
                new CreateCompactionSuccessorCommand(
                    command.ConversationId,
                    command.WorkspaceId,
                    command.AgentId,
                    profile.SourceTemplateId),
                ct);
            await RecordHandoffAsync(command, next.ConversationId, phase, null);
            var completedCompaction = compacted.Diagnostics is null
                ? compacted
                : compacted with
                {
                    Diagnostics = compacted.Diagnostics with
                    {
                        NewSessionId = next.ConversationId,
                        NewSessionTitle = next.Title,
                    },
                };

            var completedPayload = new
            {
                compactionId = command.CompactionId,
                sessionId = command.ConversationId,
                sourceSessionId = command.ConversationId,
                newSessionId = next.ConversationId,
                newSessionTitle = next.Title,
                compaction = completedCompaction,
            };

            phase = "publish_result";
            await AppendLifecycleEventAsync(
                command.ConversationId,
                command.WorkspaceId,
                command.CompactionId,
                ConversationEventTypes.ContextCompactionCompleted,
                completedPayload,
                "completed-source",
                command.TraceId,
                ct);

            // The successor conversation owns a durable origin fact. This lets
            // a freshly loaded browser reconstruct the compaction status after
            // it has switched away from the source conversation.
            await AppendLifecycleEventAsync(
                next.ConversationId,
                command.WorkspaceId,
                command.CompactionId,
                ConversationEventTypes.ContextCompactionCompleted,
                new
                {
                    compactionId = command.CompactionId,
                    sessionId = next.ConversationId,
                    sourceSessionId = command.ConversationId,
                    newSessionId = next.ConversationId,
                    newSessionTitle = next.Title,
                    compaction = completedCompaction,
                },
                "completed-successor",
                command.TraceId,
                ct);

            logger.LogInformation(
                "[Compact] completed compaction={CompactionId} old={OldConversationId} new={NewConversationId} messages={MessageCount}",
                command.CompactionId,
                command.ConversationId,
                next.ConversationId,
                completedCompaction.CompactedMessageCount);

            return new CompactionResult(
                command.CompactionId,
                completedCompaction,
                next.ConversationId,
                next.Title);
        }
        catch (Exception ex)
        {
            var failure = new CompactionFailure(
                phase == "publish_result" ? "compaction.result_publication_failed"
                    : summaryCommitted ? "compaction.session_handoff_failed" : "compaction.preparation_failed",
                phase == "publish_result" ? "摘要已保存，但整理结果通知未完成。请按记录 ID 检查状态。"
                    : summaryCommitted ? "摘要已保存，但后续会话切换未完成。请检查会话存储诊断。"
                    : "上下文整理失败，原始会话仍保留。请按记录 ID 检查诊断。",
                phase, command.CompactionId, command.TraceId, summaryCommitted,
                Guid.NewGuid().ToString("N")[..12],
                ex.Data["upstream_error_id"] as string,
                ex.Data["native_error_code"] as int?,
                ex.Data["atomic_write_attempts"] as int?);
            await RecordHandoffAsync(command, null, phase, failure.ErrorCode);
            logger.LogWarning(
                ex,
                "[Compact] failed compaction={CompactionId} conversation={ConversationId} agent={AgentId} errorId={ErrorId} phase={Phase} summaryCommitted={SummaryCommitted} upstreamErrorId={UpstreamErrorId}",
                command.CompactionId,
                command.ConversationId,
                command.AgentId, failure.ErrorId, phase, summaryCommitted, failure.UpstreamErrorId);
            try
            {
                await AppendLifecycleEventAsync(
                    command.ConversationId,
                    command.WorkspaceId,
                    command.CompactionId,
                    ConversationEventTypes.ContextCompactionFailed,
                    new
                    {
                        compactionId = command.CompactionId,
                        sessionId = command.ConversationId,
                        error = failure.Message,
                        errorType = ex.GetType().Name,
                        failure,
                    },
                    "failed",
                    command.TraceId,
                    CancellationToken.None);
            }
            catch (Exception eventError)
            {
                logger.LogError(
                    eventError,
                    "[Compact] failed to persist terminal event compaction={CompactionId}",
                    command.CompactionId);
            }

            if (ex is OperationCanceledException or AgentConfigurationException) throw;
            throw new CompactionRequestException(failure, ex);
        }
    }

    private async Task RecordHandoffAsync(RequestCompactionCommand command, string? nextId, string phase, string? errorCode)
    {
        if (journal is null) return;
        try { await journal.RecordHandoffAsync(command, nextId, phase, errorCode); }
        catch (Exception ex)
        {
            logger.LogWarning("[Compact] Handoff snapshot unavailable errorType={ErrorType}", ex.GetType().Name);
        }
    }

    private Task AppendLifecycleEventAsync(
        string conversationId,
        string workspaceId,
        string compactionId,
        string eventType,
        object payload,
        string phase,
        string? traceId,
        CancellationToken ct)
    {
        var element = JsonSerializer.SerializeToElement(payload, JsonOptions);
        var evt = new NewConversationEvent(
            EventId: $"compaction:{compactionId}:{phase}",
            Type: eventType,
            SchemaVersion: 1,
            WorkspaceId: workspaceId,
            TurnId: null,
            CommandId: compactionId,
            RunId: null,
            MessageId: null,
            CorrelationId: compactionId,
            CausationId: null,
            ProducerEventId: null,
            Payload: element,
            TraceId: traceId,
            ProducerComponent: CompactionProducerComponent);

        return eventStore.AppendAsync(
            conversationId,
            expectedVersion: -1,
            [evt],
            EventWriteCondition.ForRun($"compaction:{compactionId}", 0),
            ct);
    }
}
