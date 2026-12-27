using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;

namespace PuddingCode.Abstractions;

/// <summary>
/// Unified agent firewall. All safety checks — mode, session, capability,
/// authorization, sandbox, workspace, resource, and state — are evaluated
/// through a single entry point instead of being scattered across tool code.
/// </summary>
public interface IAgentFirewall
{
    /// <summary>
    /// Evaluate all active gates in sequence and return a single pass / deny decision.
    /// </summary>
    Task<FirewallDecision> EvaluateAsync(FirewallContext ctx, CancellationToken ct);
}

/// <summary>
/// Context passed into the firewall for a single evaluation.
/// All eight gates consume this same context object.
/// </summary>
public sealed record FirewallContext
{
    /// <summary>Descriptor of a per-invocation tool that has no public registry entry.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolDescriptor? BoundDescriptor { get; init; }

    // ── Identity ──
    public required string WorkspaceId { get; init; }
    public required string SessionId { get; init; }
    public required string AgentInstanceId { get; init; }
    public string? UserId { get; init; }
    public string? AgentTemplateId { get; init; }

    // ── Operation ──
    public required string ToolId { get; init; }
    public string? ArgumentsJson { get; init; }
    public CapabilityPolicy? Policy { get; init; }

    /// <summary>
    /// 本次执行快照确定的文件工具根目录（委派 worktree 时为 worktree 根）。
    /// WorkspaceGate 与审批目标解析必须与文件工具使用同一根目录，
    /// 不得回退到进程级静态 workspace root（委派 worktree 案例曾因此被误判越界）。
    /// </summary>
    public string? WorkingDirectory { get; init; }

    // ── Runtime state ──
    public RuntimeExecutionMode RuntimeMode { get; init; }
    public string? AgentStatus { get; init; }
    public DateTime? LastCompletedAt { get; init; }

    // ── Scenario markers (control which gates activate) ──
    public bool IsHeartbeat { get; init; }
    public bool IsAgentToAgent { get; init; }
    /// <summary>Host-validated task tool. Startup YOLO is not an agent grant.
    /// The host has already checked the live assignment, command and write scopes.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTaskAssignment { get; init; }

    /// <summary>
    /// Convenience factory from the standard <see cref="ToolExecutionContext"/>.
    /// </summary>
    public static FirewallContext FromExecutionContext(
        ToolExecutionContext context,
        CapabilityPolicy? policy = null,
        RuntimeExecutionMode? mode = null,
        string? argumentsJson = null,
        string? toolId = null,
        bool isHeartbeat = false,
        bool isAgentToAgent = false) => new()
    {
        WorkspaceId = context.WorkspaceId,
        SessionId = context.SessionId,
        AgentInstanceId = context.AgentInstanceId,
        AgentTemplateId = context.AgentTemplateId,
        UserId = context.Trace?.UserId,
        ArgumentsJson = argumentsJson,
        ToolId = toolId ?? string.Empty,
        Policy = policy,
        RuntimeMode = mode ?? RuntimeExecutionMode.Normal,
        WorkingDirectory = context.WorkingDirectory,
        IsHeartbeat = isHeartbeat,
        IsAgentToAgent = isAgentToAgent,
    };
}

/// <summary>
/// Result of a firewall evaluation.
/// </summary>
public sealed record FirewallDecision
{
    public bool Allowed { get; init; }
    public string? DenyReason { get; init; }
    public FirewallGate DeniedAtGate { get; init; }

    /// <summary>
    /// ADR-091 §4.1/F01：审批的 typed 终态（Allow/Denied/NeedHuman/DeferredDependency）。
    /// 调用端必须依赖它区分依赖等待、人工决定与拒绝，不得只用 Allowed 二分。
    /// </summary>
    public PuddingCode.Tools.ToolApprovalDecision? Disposition { get; init; }

    /// <summary>ADR-091 §4.4：稳定的协议原因码（如 approval_review_timeout）。</summary>
    public string? ReasonCode { get; init; }

    public static FirewallDecision Allow() => new() { Allowed = true };

    public static FirewallDecision Deny(string reason, FirewallGate gate) => new()
    {
        Allowed = false,
        DenyReason = reason,
        DeniedAtGate = gate,
    };

    public static FirewallDecision Deny(
        string reason,
        FirewallGate gate,
        PuddingCode.Tools.ToolApprovalDecision? disposition,
        string? reasonCode) => new()
    {
        Allowed = false,
        DenyReason = reason,
        DeniedAtGate = gate,
        Disposition = disposition,
        ReasonCode = reasonCode,
    };
}

/// <summary>
/// Ordered gate identifiers. A denial reports which gate blocked the request.
/// </summary>
public enum FirewallGate
{
    None,
    Mode,          // Gate 1 — runtime execution mode (YOLO / Safe / EStop)
    Session,       // Gate 2 — session lifecycle (Faulted / Stopped)
    Capability,    // Gate 3 — tool allowed by capability policy
    Authorization, // Gate 4 — runtime / implicit authorization
    Sandbox,       // Gate 5 — sandbox policy
    Workspace,     // Gate 6 — host file workspace boundary
    Resource,      // Gate 7 — resource permissions (shell / file-write / network)
    State,         // Gate 8 — agent state (cooldown / concurrency)
}
