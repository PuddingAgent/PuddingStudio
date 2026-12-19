using PuddingCode.Tools;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// 复用既有 <see cref="IToolApprovalService"/> 的实时动作审批与预览闸门适配器（S5/M2）。
/// <list type="bullet">
/// <item>预览模式（<c>PreviewMode=true</c>）：仅记录动作提议并拒绝派发，零副作用、零审批票据消耗。</item>
/// <item>执行模式：先走 <see cref="IToolApprovalService.CheckAsync"/>；未预放行时可提交结构化票据，
/// 但对 <see cref="ToolApprovalDecision.Denied"/> / <see cref="ToolApprovalDecision.NeedHuman"/> /
/// <see cref="ToolApprovalDecision.DeferredDependency"/> 严格 fail closed，绝不绕过审批链。</item>
/// </list>
/// </summary>
public sealed class ToolApprovalActionGateAdapter : IActionApprovalGate
{
    private readonly IToolApprovalService _approvalService;
    private readonly ToolDescriptor _computerActDescriptor;
    private readonly SessionBinding _binding;
    private readonly string _userId;
    private readonly bool _autoSubmitTicket;

    public ToolApprovalActionGateAdapter(
        IToolApprovalService approvalService,
        ToolDescriptor computerActDescriptor,
        SessionBinding binding,
        string userId,
        bool autoSubmitTicket = true)
    {
        _approvalService = approvalService ?? throw new ArgumentNullException(nameof(approvalService));
        _computerActDescriptor = computerActDescriptor ?? throw new ArgumentNullException(nameof(computerActDescriptor));
        _binding = binding ?? throw new ArgumentNullException(nameof(binding));
        _userId = string.IsNullOrWhiteSpace(userId)
            ? throw new ArgumentException("UserId is required for tool approval.", nameof(userId))
            : userId;
        _autoSubmitTicket = autoSubmitTicket;
    }

    public ActionProposal? PreviewedProposal { get; private set; }
    public RealtimeApprovalRecord? LastApproval { get; private set; }

    public async Task<ApprovalOutcome> ConfirmAsync(ApprovalRequest request, CancellationToken ct)
    {
        if (request.PreviewMode)
        {
            PreviewedProposal = request.Proposal;
            LastApproval = new RealtimeApprovalRecord(
                request.ActionId,
                PreviewMode: true,
                ApprovalOutcome.Rejected,
                Decision: null,
                TicketId: null,
                AllowlistRuleId: null,
                ReasonCode: "preview_only",
                Message: "当前处于预览模式，已生成单步动作提议并暂停等待用户确认执行。");
            return ApprovalOutcome.Rejected;
        }

        var argsJson = ComputerWindowToolActionExecutorAdapter.SerializeComputerActArguments(request.Proposal);
        var execRequest = new ToolApprovalExecutionRequest
        {
            WorkspaceId = _binding.WorkspaceId,
            SessionId = _binding.SessionId,
            AgentInstanceId = _binding.AgentInstanceId,
            UserId = _userId,
            ToolId = _computerActDescriptor.ToolId,
            ActualArgumentsJson = argsJson,
        };

        var check = await _approvalService.CheckAsync(execRequest, _computerActDescriptor, ct);
        if (check.IsApproved)
        {
            LastApproval = new RealtimeApprovalRecord(
                request.ActionId,
                PreviewMode: false,
                ApprovalOutcome.Approved,
                Decision: ToolApprovalDecision.Approved,
                TicketId: check.TicketId,
                AllowlistRuleId: check.AllowlistRuleId,
                ReasonCode: check.ReasonCode,
                Message: check.Message);
            return ApprovalOutcome.Approved;
        }

        if (!_autoSubmitTicket || check.Disposition == ToolApprovalDecision.Denied)
        {
            LastApproval = new RealtimeApprovalRecord(
                request.ActionId,
                PreviewMode: false,
                ApprovalOutcome.Rejected,
                Decision: check.Disposition ?? ToolApprovalDecision.Denied,
                TicketId: check.TicketId,
                AllowlistRuleId: check.AllowlistRuleId,
                ReasonCode: check.ReasonCode,
                Message: check.Message);
            return ApprovalOutcome.Rejected;
        }

        var ticketRequest = new ToolApprovalTicketRequest
        {
            TicketKind = ToolApprovalTicketKind.SingleInvocation,
            ToolId = _computerActDescriptor.ToolId,
            CommandName = request.Proposal.Action,
            Purpose = $"单窗口实时桌面操作：{request.Instruction}",
            Necessity = $"在已绑定窗口 handle={_binding.Window.Handle} 上执行单步动作 {request.Proposal.Action}。",
            FactBasis =
            [
                $"snapshotId={request.Proposal.SnapshotId}",
                $"intentVersion={request.IntentVersion}",
                $"windowHandle={_binding.Window.Handle}",
            ],
            RequestedArgumentsJson = argsJson,
            TargetResources = [$"window:{_binding.Window.Handle}"],
            AuthorizedArea = [$"window:{_binding.Window.Handle}"],
            MayDamageOrDeleteData = false,
            IsIrreversibleOperation = false,
            OperationContext = $"realtime-desktop-m2 run={_binding.RunId}",
            UserConsentStatus = ToolApprovalUserConsentStatus.Explicit,
            RequestedScope = ToolApprovalScope.Once,
        };

        var identity = new ToolApprovalIdentity
        {
            WorkspaceId = _binding.WorkspaceId,
            SessionId = _binding.SessionId,
            AgentInstanceId = _binding.AgentInstanceId,
            UserId = _userId,
        };

        var submitted = await _approvalService.SubmitAsync(ticketRequest, identity, _computerActDescriptor, ct);
        if (submitted.Decision != ToolApprovalDecision.Approved)
        {
            LastApproval = new RealtimeApprovalRecord(
                request.ActionId,
                PreviewMode: false,
                ApprovalOutcome.Rejected,
                Decision: submitted.Decision,
                TicketId: submitted.TicketId,
                AllowlistRuleId: submitted.AllowlistRuleId,
                ReasonCode: submitted.ReasonCode,
                Message: submitted.DecisionReason);
            return ApprovalOutcome.Rejected;
        }

        // Consume the approved single-use ticket via CheckAsync so the audit trail and argument hash match.
        var recheck = await _approvalService.CheckAsync(execRequest, _computerActDescriptor, ct);
        var outcome = recheck.IsApproved ? ApprovalOutcome.Approved : ApprovalOutcome.Rejected;
        LastApproval = new RealtimeApprovalRecord(
            request.ActionId,
            PreviewMode: false,
            outcome,
            Decision: recheck.IsApproved ? ToolApprovalDecision.Approved : (recheck.Disposition ?? ToolApprovalDecision.Denied),
            TicketId: recheck.TicketId ?? submitted.TicketId,
            AllowlistRuleId: recheck.AllowlistRuleId ?? submitted.AllowlistRuleId,
            ReasonCode: recheck.ReasonCode ?? submitted.ReasonCode,
            Message: recheck.Message);
        return outcome;
    }
}
