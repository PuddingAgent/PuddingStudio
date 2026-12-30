namespace PuddingPlatform.Services;

/// <summary>
/// Chat UI P0#1: 审批事件类型常量（与 Chat UI 前端契约一致）。
/// <para>
/// 这两个类型直接写入 conversation_events.type（payload 为 JSON 字符串），
/// 通过既有 ADR-057 SSE 流原样透传，不修改任何表结构。
/// </para>
/// </summary>
public static class ApprovalEventTypes
{
    public const string ApprovalRequested = "approval.requested";
    public const string ApprovalResolved = "approval.resolved";

    /// <summary>全部审批事件类型（白名单/注册点）。</summary>
    public static readonly string[] All = [ApprovalRequested, ApprovalResolved];
}

/// <summary>
/// Chat UI P1#5: Plan 模式事件类型常量（与 Chat UI 前端契约一致）。
/// <para>
/// plan.proposal —— Agent 提出可编辑计划（步骤列表），前端渲染 <c>EditablePlanCard</c>；
/// plan.finalized —— 用户对计划做出决定（approve_and_build / manual / keep_planning），
/// 由 PlanController 写入。两个类型直接写入 conversation_events.type，
/// 通过既有 ADR-057 SSE 流原样透传，不修改任何表结构。
/// </para>
/// </summary>
public static class PlanEventTypes
{
    public const string PlanProposal = "plan.proposal";
    public const string PlanFinalized = "plan.finalized";

    /// <summary>全部计划事件类型（白名单/注册点）。</summary>
    public static readonly string[] All = [PlanProposal, PlanFinalized];
}
