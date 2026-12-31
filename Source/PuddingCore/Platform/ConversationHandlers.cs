using PuddingCode.Runtime;

namespace PuddingCode.Platform;

// ════════════════════════════════════════════════════════════════
// ADR-059: 拆分的 Conversation 应用 Handler 接口。
// 每个接口拥有独立的输入、权限、事务和测试。
// ════════════════════════════════════════════════════════════════

/// <summary>提交用户 Turn 的应用入口。</summary>
public interface ISubmitTurnHandler
{
    Task<AcceptanceResult> HandleAsync(SubmitTurnCommand command, CancellationToken ct);
}

/// <summary>取消正在运行的 Turn。</summary>
public interface IRequestTurnCancellationHandler
{
    Task<CancelTurnResult> HandleAsync(RequestTurnCancellationCommand command, CancellationToken ct);
}

/// <summary>创建 Steering 注入消息。</summary>
public interface ICreateSteeringHandler
{
    Task<CreateSteeringResult> HandleAsync(CreateSteeringCommand command, CancellationToken ct);
}

/// <summary>请求 Conversation 压缩。</summary>
public interface IRequestCompactionHandler
{
    Task<CompactionResult> HandleAsync(RequestCompactionCommand command, CancellationToken ct);
}

// ════════════════════════════════════════════════════════════════
// 应用命令 DTO（不含 HTTP 类型、不含 LLM 配置）
// ════════════════════════════════════════════════════════════════

public sealed record SubmitTurnCommand(
    string ConversationId,
    string WorkspaceId,
    string UserId,
    string ClientRequestId,
    string ClientMessageId,
    RecipientRequest Recipients,
    IReadOnlyList<ContentPart> Content,
    IReadOnlyDictionary<string, string>? Metadata)
{
    /// <summary>
    /// 仅允许进程内 Message Gateway 设置。HTTP Controller 不从请求 DTO 映射此值，
    /// 因而普通客户端不能伪造 gateway_* 回复路由事实。
    /// </summary>
    public bool IsTrustedGatewayIngress { get; init; }

    /// <summary>
    /// Only the in-process Message Fabric dispatcher may set this flag. HTTP
    /// controllers do not map it, so clients cannot forge reply-routing facts.
    /// </summary>
    public bool IsTrustedMessageFabricIngress { get; init; }

    /// <summary>
    /// Only the in-process canonical Work backend may set this flag. It is the sole provenance anchor that allows the
    /// reserved <c>agent_work_*</c> acceptance markers into persisted facts; every HTTP ingress leaves it false, so a
    /// client can never turn an ordinary chat turn into a managed Work budget identity.
    /// </summary>
    public bool IsTrustedCanonicalWorkIngress { get; init; }
}

public sealed record RequestTurnCancellationCommand(
    string ConversationId,
    string TurnId,
    string UserId);

public sealed record CreateSteeringCommand(
    string ConversationId,
    string TurnId,
    string Text,
    int Priority,
    string UserId)
{
    /// <summary>Optional route fence supplied by HTTP callers.</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>Optional Agent fence supplied by clients with an Agent-scoped view.</summary>
    public string? AgentId { get; init; }

    /// <summary>Optional UI queue item that was converted from queued to steering.</summary>
    public string? SourceQueueItemId { get; init; }
}

public sealed record RequestCompactionCommand(
    string ConversationId,
    string WorkspaceId,
    string AgentId,
    ContextCompactionLevel Level,
    string Reason,
    string CompactionId,
    string? UserId)
{
    /// <summary>
    /// P0-4f: 从发起压缩的上下文透传的 trace_id，由两个手动 /compact 入口显式赋值：
    /// HTTP 入口在服务端创建根 Trace；系统/飞书入口在系统命令边界创建根 Trace
    /// （入站 SystemCommandRequest 无 trace 字段，无继承来源；未来若入站消息携带
    /// trace 字段应优先继承）。RequestCompactionHandler 只透传、不生成、不 fallback；
    /// 历史 trace_id=null 保留、不回填。CompactionId 仍承担业务幂等，与 TraceId 不混用。
    /// </summary>
    public string? TraceId { get; init; }
}

public sealed record CancelTurnResult(
    string ConversationId,
    string TurnId,
    string Status);

public sealed record CreateSteeringResult(
    string SteeringId, string Status = "queued_for_next_round");

public sealed record CompactionResult(
    string CompactionId,
    ContextCompactionResult Compaction,
    string NewConversationId,
    string? NewConversationTitle);

/// <summary>
/// 创建压缩后的后继 Conversation，并按持久步骤收敛 Agent 主会话身份。
/// 该接口隔离 Session 存储、Agent manifest 与重定向存储，压缩 Handler
/// 不得直接读取数据库或配置文件。切换可能部分完成，失败不能推翻已保存的摘要事实。
/// </summary>
public interface ICompactionSessionSuccessor
{
    Task<CompactionSuccessor> CreateAsync(
        CreateCompactionSuccessorCommand command,
        CancellationToken ct);
}

public sealed record CreateCompactionSuccessorCommand(
    string PreviousConversationId,
    string WorkspaceId,
    string AgentId,
    string? SourceTemplateId);

public sealed record CompactionSuccessor(
    string ConversationId,
    string? Title);

/// <summary>Local diagnostics only. No conversation state or protocol changes.</summary>
public interface ICompactionHandoffJournal
{
    Task RecordHandoffAsync(RequestCompactionCommand request, string? nextSessionId, string phase, string? errorCode);
}

/// <summary>Verbatim local evidence. Callers must authorize the source and any linked session before disclosure.</summary>
public interface ICompactionSnapshotReader
{
    Task<IReadOnlyList<CompactionSnapshotStage>> ReadAsync(
        string workspaceId, string sessionId, string compactionId, CancellationToken ct);
}

public sealed record CompactionSnapshotStage(string Kind, DateTimeOffset AtUtc, System.Text.Json.JsonElement Detail);
