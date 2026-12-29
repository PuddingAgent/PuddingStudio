using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Goals;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Conversation;

/// <summary>
/// System-command boundary. A handled command writes a user/system transcript pair,
/// but never creates an execution command, ConversationTurn, or Agent run.
/// </summary>
public sealed class SystemCommandHandler(
    PlatformDbContext db,
    IRuntimeControlService runtimeControl,
    IAgentAccessLevelService accessLevels,
    IRequestCompactionHandler requestCompactionHandler,
    ISystemStatusSnapshotProvider statusSnapshotProvider,
    IGoalCommandService goalCommandService,
    IToolAuthorizationService toolAuthorizationService,
    IAgentReasoningEffortStore reasoningEffortStore,
    ILogger<SystemCommandHandler> logger) : ISystemCommandHandler
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<SystemCommandResult> HandleAsync(
        SystemCommandRequest request,
        CancellationToken ct = default)
    {
        Validate(request);

        var commandText = request.CommandText.Trim();
        var isParsed = SystemCommandParser.TryParse(commandText, out var command);

        var existing = await db.ChatMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                message =>
                    message.CommandId == request.ClientRequestId &&
                    message.MessageId == request.ResponseMessageId,
                ct);
        if (existing is not null)
        {
            // 用户 2026-09-19：/yolo 已从「进程态 YOLO」归并到 Agent 级访问级别并落盘持久，
            // 命令重放不再需要「重新授予」——重放若照旧写入，会把已到期的临时授权续期，
            // 反而放大权限。因此这里刻意不再改写任何状态。
            // A state-changing command such as /compact can move the Agent's
            // main conversation before Feishu retries the same message. Stable
            // gateway IDs remain authoritative across that conversation switch.
            return BuildResult(
                request with { ConversationId = existing.SessionId },
                existing.Content,
                runtimeControl.Mode);
        }

        string responseMessage;
        if (!isParsed)
        {
            responseMessage =
                $"Unknown Pudding command '{commandText}'. Send /help for available commands.";
        }
        else if (SystemCommandParser.RequiresPrivilege(command)
                 && !request.IsPrivilegedUser)
        {
            var channel = string.IsNullOrWhiteSpace(request.SourceChannel)
                ? "external"
                : request.SourceChannel;
            responseMessage =
                $"Permission denied: the current {channel} user is not in the configured whitelist for privileged command '{command.RawText}'.";
        }
        else if (command.Action == SystemCommandAction.Help)
        {
            responseMessage = ToolAuthorizationDefaults.BuildHelpMessage(
                command.TargetId);
        }
        else if (command.CommandKind == SystemCommandKind.WhoAmI)
        {
            responseMessage = BuildWhoAmIMessage(request);
        }
        else if (command.CommandKind == SystemCommandKind.Status)
        {
            responseMessage = await HandleStatusAsync(request, ct);
        }
        else if (command.CommandKind == SystemCommandKind.Resume)
        {
            // A privileged local command only. Never forward the failed input or restart a stopped session.
            responseMessage = runtimeControl.GetStatus(request.ConversationId).Session?.State switch
            {
                SessionState.Faulted when runtimeControl.ResetSessionFault(request.ConversationId).Success =>
                    "已解除当前会话的暂停。之前的请求不会自动重试，请核对已完成的操作后发送下一条消息。",
                SessionState.Stopping or SessionState.Stopped or SessionState.Terminated =>
                    "当前会话已停止，无法用 /resume 恢复。请新建会话。",
                _ => "当前会话没有因连续失败而暂停，无需恢复。可发送 /status 查看状态。"
            };
        }
        else if (command.CommandKind == SystemCommandKind.Compact
                 && command.Action == SystemCommandAction.Run)
        {
            responseMessage = await HandleCompactAsync(request, ct);
        }
        else if (command.CommandKind == SystemCommandKind.Goal
                 && command.Action == SystemCommandAction.Run)
        {
            // ADR-074 G1：/goal 统一入口（Web/Desktop WebView/Connector 网关共用）。
            // 命令不创建 Agent Turn；完整 grammar 由 GoalCommandTextParser 裁决。
            responseMessage = await HandleGoalAsync(request, command.RawText, ct);
        }
        else if (command.CommandKind == SystemCommandKind.Authorization)
        {
            // P0-AUTH-A：/authorize、/deny、/revoke 过去落到兜底分支，被回答
            // "this system command is not implemented yet."，使 3df7d2a 新增的
            // "Ask the user to approve it with /authorize" 引导文案指向死路。
            // 这里接线到 IToolAuthorizationService：人工授权是持久态 grant，
            // 与进程态 YOLO（runtimeControl.SetMode）互不耦合。
            responseMessage = await HandleToolAuthorizationAsync(request, command, ct);
        }
        else if (IsYolo(command))
        {
            // 用户 2026-09-19：/yolo 不再切进程态运行时模式，统一走权限控制体系
            // （Agent 级访问级别），避免「命令一套、下拉一套」两头并行。
            responseMessage = HandleYoloCommand(request, command, accessLevels);
        }
        else if (command.CommandKind == SystemCommandKind.Effort)
        {
            // 用户 2026-10-25：外部渠道（飞书）的入站消息不带「执行偏好」metadata，
            // 因此思考强度必须有持久落点——写进该 Agent 的配置，而不是只活在浏览器本地。
            // 与聊天面板下拉共用同一条写入路径（IWorkspaceAgentFileService.UpdateReasoningEffortAsync），
            // 所以「命令里改完，面板刷新也是同一个值」。
            responseMessage = await HandleEffortAsync(request, command, ct);
        }
        else
        {
            responseMessage =
                $"Pudding intercepted '{command.RawText}', but this system command is not implemented yet.";
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sourceMetadata = JsonSerializer.Serialize(
            new
            {
                sourceType = "system_command",
                sourceId = "system",
                sourceName = "System",
                sourceChannel = request.SourceChannel,
                externalUserId = request.ExternalUserId,
                privilegedUser = request.IsPrivilegedUser,
            },
            JsonOptions);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (!await db.ChatMessages.AnyAsync(
                    message => message.MessageId == request.ClientMessageId,
                    ct))
            {
                db.ChatMessages.Add(new ChatMessageEntity
                {
                    MessageId = request.ClientMessageId,
                    SessionId = request.ConversationId,
                    WorkspaceId = request.WorkspaceId,
                    AgentInstanceId = request.AgentId,
                    Role = "user",
                    Content = commandText,
                    TurnId = request.ClientRequestId,
                    CommandId = request.ClientRequestId,
                    UserId = request.UserId,
                    CreatedAt = now,
                });
            }

            if (!await db.ChatMessages.AnyAsync(
                    message => message.MessageId == request.ResponseMessageId,
                    ct))
            {
                db.ChatMessages.Add(new ChatMessageEntity
                {
                    MessageId = request.ResponseMessageId,
                    SessionId = request.ConversationId,
                    WorkspaceId = request.WorkspaceId,
                    AgentInstanceId = request.AgentId,
                    Role = "agent",
                    Content = responseMessage,
                    TurnId = request.ClientRequestId,
                    CommandId = request.ClientRequestId,
                    MetadataJson = sourceMetadata,
                    CreatedAt = now + 1,
                });
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        logger.LogInformation(
            "[SystemCommand] handled command={Command} parsed={Parsed} privileged={Privileged} workspace={WorkspaceId} conversation={ConversationId} user={UserId} mode={Mode}",
            commandText,
            isParsed,
            isParsed && SystemCommandParser.RequiresPrivilege(command),
            request.WorkspaceId,
            request.ConversationId,
            request.UserId,
            runtimeControl.Mode);

        return BuildResult(request, responseMessage, runtimeControl.Mode);
    }

    private static SystemCommandResult BuildResult(
        SystemCommandRequest request,
        string message,
        RuntimeExecutionMode mode) =>
        new(
            request.ConversationId,
            request.ClientMessageId,
            request.ResponseMessageId,
            request.CommandText.Trim(),
            message,
            mode.ToString());

    /// <summary>
    /// /yolo 的三种形态：`/yolo` 持久完全访问；`/yolo 5m`（或任意 &lt;n&gt;s/&lt;n&gt;m/&lt;n&gt;h）临时授权，
    /// 到期由 <see cref="AgentAccessLevelState.IsFullAt"/> 自动回落；`/yolo off`（等价 auto）撤销。
    /// 作用域是该 Agent，不是进程，也不是工作区。
    /// </summary>
    private static string HandleYoloCommand(
        SystemCommandRequest request,
        SystemCommand command,
        IAgentAccessLevelService accessLevels)
    {
        var argument = ExtractYoloArgument(command.RawText);
        var actor = $"user:{request.UserId}";

        if (argument is "off" or "auto" or "revoke")
        {
            accessLevels.Set(request.AgentId, AgentAccessLevel.Auto, actor: actor);
            return $"Agent '{request.AgentId}' 的访问级别已撤销：「完全访问」已关闭，回到自动审批。";
        }

        var ttl = ParseYoloDuration(argument);
        if (argument is not null && ttl is null)
        {
            return $"无法识别的 /yolo 参数 '{argument}'。用法："
                + "/yolo（持久完全访问）、/yolo 5m（5 分钟临时授权）、/yolo off（撤销）。";
        }

        var state = accessLevels.Set(request.AgentId, AgentAccessLevel.Full, ttl, actor);
        var scope = state.ExpiresAtUtc is { } expires
            ? $"临时授权，至 {expires.ToLocalTime():yyyy-MM-dd HH:mm:ss} 自动回落为自动审批"
            : "持续生效，直至用 /yolo off 撤销";
        return $"Agent '{request.AgentId}' 的访问级别已设为「完全访问」（{scope}）。";
    }

    /// <summary>
    /// `/effort` —— 读写该 Agent 的显式思考强度：无参数只回显，`high` / `max` 写入，
    /// `auto` 清除并回到模型默认。
    ///
    /// 为什么这个命令必须有持久落点：飞书等外部渠道的入站 metadata 会被过滤掉
    /// gateway_* 前缀键，因此消息本身永远带不上「执行偏好」；只有写进 Agent 配置，
    /// 下一轮才能由 ReasoningEffortPolicy 的 Configured 层接管。
    ///
    /// 合法性不在这一层重复判断：解析层只做粗筛，最终裁决在
    /// <see cref="ReasoningEffortPolicy.TryNormalizeSelection"/>，避免两处规则漂移。
    /// </summary>
    private async Task<string> HandleEffortAsync(
        SystemCommandRequest request,
        SystemCommand command,
        CancellationToken ct)
    {
        var argument = ExtractCommandArgument(command.RawText);
        try
        {
            if (argument is null)
            {
                var current = await reasoningEffortStore.GetReasoningEffortAsync(
                    request.WorkspaceId, request.AgentId, ct);
                return current is null
                    ? $"/effort：Agent '{request.AgentId}' 当前没有显式档位，跟随模型默认。用法：/effort high|max|auto。"
                    : $"/effort：Agent '{request.AgentId}' 当前档位 {current}（{ReasoningEffortPolicy.Label(current)}）。用法：/effort high|max|auto。";
            }

            var applied = await reasoningEffortStore.SetReasoningEffortAsync(
                request.WorkspaceId, request.AgentId, argument, ct);
            return applied is null
                ? $"/effort auto：已清除 Agent '{request.AgentId}' 的显式档位，回到模型默认。"
                : $"/effort {applied}：Agent '{request.AgentId}' 的思考强度已写入配置（{ReasoningEffortPolicy.Label(applied)}），下一轮起对所有渠道生效。";
        }
        catch (ArgumentException ex)
        {
            return $"/effort：{ex.Message}";
        }
        catch (KeyNotFoundException)
        {
            return $"/effort：找不到 Agent '{request.AgentId}'（工作区与 Agent 不匹配）。";
        }
    }

    /// <summary>`/yolo` 后的第一个参数；无参数返回 null（= 持久完全访问）。</summary>
    private static string? ExtractYoloArgument(string rawText)
        => ExtractCommandArgument(rawText);

    /// <summary>斜杠命令后的第一个参数（小写）；无参数返回 null。</summary>
    private static string? ExtractCommandArgument(string rawText)
    {
        var parts = rawText.Trim().Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? parts[1].ToLowerInvariant() : null;
    }

    /// <summary>解析 &lt;n&gt;s / &lt;n&gt;m / &lt;n&gt;h；无参数返回 null（= 持久）。</summary>
    private static TimeSpan? ParseYoloDuration(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var span = token.AsSpan().Trim();
        if (span.Length < 2 || !int.TryParse(span[..^1], out var value) || value <= 0)
            return null;

        return span[^1] switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            _ => null,
        };
    }

    private static bool IsYolo(SystemCommand command)
        => command.CommandKind == SystemCommandKind.Yolo
           && command.Action == SystemCommandAction.Run;

    private async Task<string> HandleStatusAsync(
        SystemCommandRequest request,
        CancellationToken ct)
    {
        try
        {
            var snapshot = await statusSnapshotProvider.GetAsync(
                new SystemStatusSnapshotRequest(
                    request.WorkspaceId,
                    request.ConversationId,
                    request.AgentId),
                ct);
            return BuildStatusMessage(snapshot);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[SystemCommand] status failed workspace={WorkspaceId} conversation={ConversationId} agent={AgentId} user={UserId}",
                request.WorkspaceId,
                request.ConversationId,
                request.AgentId,
                request.UserId);
            return "Pudding status is temporarily unavailable. Check the backend diagnostics for details.";
        }
    }

    private static string BuildStatusMessage(SystemStatusSnapshot snapshot)
    {
        var model = string.IsNullOrWhiteSpace(snapshot.ModelId)
            ? "unavailable"
            : string.IsNullOrWhiteSpace(snapshot.ProviderId)
                ? InlineCode(snapshot.ModelId)
                : InlineCode($"{snapshot.ProviderId}/{snapshot.ModelId}");
        var template = string.IsNullOrWhiteSpace(snapshot.SourceTemplateId)
            ? string.Empty
            : $" · template {InlineCode(snapshot.SourceTemplateId)}";
        var context = snapshot.ContextHealth is not { } health
            ? "unavailable"
            : $"{FormatTokens(health.RemainingTokens)} remaining / " +
              $"{FormatTokens(health.EffectiveWindowTokens)} effective " +
              $"({FormatTokens(health.UsedTokens)} used, " +
              $"{health.UsageRatio.ToString("P1", CultureInfo.InvariantCulture)}, " +
              $"{health.State}; source={health.UsageSource}, confidence={health.UsageConfidence})";
        var runtime =
            $"{InlineCode(snapshot.RuntimeMode.ToString())} · " +
            $"{snapshot.ActiveRuntimeSessions} active session(s) · " +
            $"{snapshot.SessionWindowErrorCount} error(s) in the runtime window";

        var lines = new List<string>
        {
            "**Pudding status**",
            $"- Agent: {snapshot.AgentDisplayName} ({InlineCode(snapshot.AgentId)}){template}",
            $"- Session: {InlineCode(snapshot.SessionState.ToString())} ({InlineCode(snapshot.ConversationId)}) · {snapshot.RunningSubAgents} running sub-agent(s)",
            $"- Context: {context}",
            $"- Model: {model}",
            $"- Runtime: {runtime}",
            $"- Capabilities: {snapshot.CapabilityCount}",
        };

        if (!string.IsNullOrWhiteSpace(snapshot.SessionFaultSummary))
            lines.Add("- Fault: present; inspect authenticated backend diagnostics for details");
        if (snapshot.Warnings.Count > 0)
            lines.Add($"- Warnings: {string.Join("; ", snapshot.Warnings)}");

        return string.Join('\n', lines);
    }

    private static string FormatTokens(int tokens)
        => tokens >= 1_000
            ? $"{tokens / 1_000d:0.0}k"
            : tokens.ToString(CultureInfo.InvariantCulture);

    private static string InlineCode(string value)
        => $"`{value.Replace("`", "ˋ", StringComparison.Ordinal)}`";

    private async Task<string> HandleCompactAsync(
        SystemCommandRequest request,
        CancellationToken ct)
    {
        // P0-4f: 系统/飞书 /compact 入口。入站 SystemCommandRequest 无 TraceId/correlation
        // 字段（唯一构造点 SystemCommandsController 亦无 trace 头/字段，见 EVIDENCE 调研结论），
        // 因此在系统命令边界创建根 Trace。继承与创建两条路径必须显式区分、禁止静默 fallback：
        // 未来入站消息若携带 trace 字段，应在此优先继承而非重新创建。
        var trace = RuntimeTraceContext.CreateNew(
            sessionId: request.ConversationId,
            workspaceId: request.WorkspaceId,
            userId: request.UserId,
            executionId: request.ClientRequestId);
        try
        {
            var result = await requestCompactionHandler.HandleAsync(
                new RequestCompactionCommand(
                    request.ConversationId,
                    request.WorkspaceId,
                    request.AgentId,
                    ContextCompactionLevel.Full,
                    $"system command /compact from {request.SourceChannel ?? "web"}",
                    request.ClientRequestId,
                    request.UserId)
                {
                    TraceId = trace.TraceId,
                },
                ct);
            var title = string.IsNullOrWhiteSpace(result.NewConversationTitle)
                ? result.NewConversationId
                : result.NewConversationTitle;

            return
                $"Context compaction completed. Compacted {result.Compaction.CompactedMessageCount} messages; " +
                $"context tokens {result.Compaction.BeforeTokens} -> {result.Compaction.AfterTokens}. " +
                $"Future messages will continue in `{title}` (`{result.NewConversationId}`).";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[SystemCommand] compact failed workspace={WorkspaceId} conversation={ConversationId} agent={AgentId} user={UserId}",
                request.WorkspaceId,
                request.ConversationId,
                request.AgentId,
                request.UserId);
            return $"Context compaction failed: {ex.Message}";
        }
    }

    private static string BuildWhoAmIMessage(SystemCommandRequest request)
    {
        if (!string.Equals(
                request.SourceChannel,
                "feishu",
                StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(request.ExternalUserId))
        {
            return "Feishu user ID is unavailable because this command did not originate from a verified Feishu message.";
        }

        return $"Your Feishu user ID (open_id) is `{request.ExternalUserId}`.";
    }

    private async Task<string> HandleGoalAsync(
        SystemCommandRequest request,
        string commandText,
        CancellationToken ct)
    {
        if (!GoalCommandRequest.TryCreate(
                request.WorkspaceId,
                request.ConversationId,
                request.AgentId,
                request.UserId,
                request.ClientRequestId,
                commandText,
                request.SourceChannel,
                out var goalRequest,
                out var errorCode,
                out var errorMessage))
        {
            return $"Goal 命令无法解析：{errorMessage} 发送 /goal -help 查看语法。";
        }

        var result = await goalCommandService.ExecuteAsync(goalRequest!, ct);
        return result.Message;
    }

    /// <summary>
    /// Applies a user-authored tool authorization command (/authorize, /deny, /revoke).
    /// The command boundary stays unchanged: no execution command, ConversationTurn,
    /// or Agent run is created — only the authorization grant store is mutated and the
    /// service message is returned as the system reply.
    /// </summary>
    private async Task<string> HandleToolAuthorizationAsync(
        SystemCommandRequest request,
        SystemCommand command,
        CancellationToken ct)
    {
        var context = new ToolAuthorizationContext
        {
            WorkspaceId = request.WorkspaceId,
            SessionId = request.ConversationId,
            AgentInstanceId = request.AgentId,
            UserId = request.UserId,
            ToolId = command.TargetId,
        };

        // Handled=false 时也返回服务给的 Message，不吞掉失败原因。
        var result = await toolAuthorizationService.ApplyCommandAsync(
            command.ToToolAuthorizationCommand(),
            context,
            ct);

        return result.Message;
    }

    private static void Validate(SystemCommandRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ResponseMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CommandText);
    }
}
