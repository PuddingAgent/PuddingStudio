using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using PuddingAgent.Tools;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// S5/M2 单窗口文字原型宿主入口：受默认关闭开关控制，串联纯 BCL 协调器与
/// 宿主侧工具（<c>computer_snapshot</c>/<c>computer_act</c>）、审批（<see cref="IToolApprovalService"/>）
/// 及 <c>ResponsesLlmGateway</c>（首选 <c>deepseek-flash</c>）。
/// </summary>
public interface IRealtimeDesktopPrototypeService
{
    bool IsEnabled { get; }

    Task<RealtimeTextTurnResult> ExecuteTextTurnAsync(
        RealtimeTextTurnRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// 设计方案 §2：用专用/合成窗口做「看图 → 返回目标 → 复读变化」能力验证，
    /// 同时检查冻结路由（SupportsVision=true &amp; Protocol=responses）、image.attached 与 visual.canPoint。
    /// </summary>
    Task<RealtimeVisionCapabilityProbeResult> ProbeVisionCapabilityAsync(
        RealtimeTextTurnRequest request,
        CancellationToken ct = default);

    Task<bool> InterruptSessionAsync(
        string sessionKey,
        InterruptReason reason,
        CancellationToken ct = default);

    Task EmergencyDisableAllAsync(CancellationToken ct = default);
}

public sealed class RealtimeDesktopPrototypeService : IRealtimeDesktopPrototypeService
{
    private readonly IOptionsMonitor<RealtimeDesktopAgentOptions> _options;
    private readonly ComputerSnapshotTool _snapshotTool;
    private readonly ComputerActTool _actTool;
    private readonly IToolApprovalService _approvalService;
    private readonly IRealtimeLlmGatewayFactory _gatewayFactory;
    private readonly IWindowWriteLock _writeLock;
    private readonly IVisualArtifactLocalFileResolver _localArtifactResolver;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, RealtimeSessionCoordinator> _activeCoordinators = new(StringComparer.Ordinal);
    private volatile bool _emergencyDisabled;

    public RealtimeDesktopPrototypeService(
        IOptionsMonitor<RealtimeDesktopAgentOptions> options,
        ComputerSnapshotTool snapshotTool,
        ComputerActTool actTool,
        IToolApprovalService approvalService,
        IRealtimeLlmGatewayFactory gatewayFactory,
        IWindowWriteLock writeLock,
        IVisualArtifactLocalFileResolver localArtifactResolver,
        TimeProvider timeProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _snapshotTool = snapshotTool ?? throw new ArgumentNullException(nameof(snapshotTool));
        _actTool = actTool ?? throw new ArgumentNullException(nameof(actTool));
        _approvalService = approvalService ?? throw new ArgumentNullException(nameof(approvalService));
        _gatewayFactory = gatewayFactory ?? throw new ArgumentNullException(nameof(gatewayFactory));
        _writeLock = writeLock ?? throw new ArgumentNullException(nameof(writeLock));
        _localArtifactResolver = localArtifactResolver ?? throw new ArgumentNullException(nameof(localArtifactResolver));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public bool IsEnabled => !_emergencyDisabled && _options.CurrentValue.Enabled;

    public async Task<RealtimeTextTurnResult> ExecuteTextTurnAsync(
        RealtimeTextTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var opts = _options.CurrentValue;
        if (_emergencyDisabled || !opts.Enabled)
            return RealtimeTextTurnResult.Disabled();

        if (!request.Binding.IsValid)
        {
            return new RealtimeTextTurnResult
            {
                Message = "会话绑定信息不完整（workspace/session/agent/run/window 必填）。",
            };
        }

        if (request.Binding.IsSubAgent)
        {
            return new RealtimeTextTurnResult
            {
                Message = "子代理不得继承或启动窗口控制会话（设计方案 §4.1）。",
            };
        }

        var previewMode = request.PreviewOnly ?? opts.DefaultPreviewMode;
        var clock = new SystemRealtimeClock(_timeProvider);
        var artifactStore = new RealtimeSnapshotArtifactStore();
        var observer = new ComputerWindowToolObserverAdapter(
            _snapshotTool,
            artifactStore,
            clock,
            request.FrozenLlmRoute,
            _localArtifactResolver,
            request.CapabilityPolicy,
            TimeSpan.FromSeconds(Math.Max(1, opts.ControlSnapshotTtlSeconds)));
        var planner = new ResponsesRealtimePlannerAdapter(
            _gatewayFactory,
            artifactStore,
            request.Binding.WorkspaceId,
            request.FrozenLlmRoute);
        var executor = new ComputerWindowToolActionExecutorAdapter(_actTool, request.CapabilityPolicy);
        var approvalGate = new ToolApprovalActionGateAdapter(
            _approvalService,
            _actTool.Descriptor,
            request.Binding,
            request.UserId,
            request.AutoSubmitApprovalTicket);

        var coordinator = new RealtimeSessionCoordinator(
            request.Binding,
            request.Grant,
            clock,
            observer,
            planner,
            executor,
            budget: opts.CreateSessionBudget(),
            approvalGate: approvalGate,
            writeLock: _writeLock,
            previewMode: previewMode,
            changeDetectionOptions: opts.CreateChangeDetectionOptions(),
            localIntentOptions: opts.CreateLocalIntentModelOptions(),
            offlineCombo: opts.EnableOfflineComboExperiment);

        var sessionKey = BuildSessionKey(request.Binding);
        _activeCoordinators[sessionKey] = coordinator;
        try
        {
            var outcome = await coordinator.ExecuteInstructionAsync(
                request.Instruction,
                explicitGoal: request.ExplicitGoal,
                ct: ct);

            var lastVisual = artifactStore.LastVisual;
            var previewBlocked = previewMode && approvalGate.PreviewedProposal is not null;

            return new RealtimeTextTurnResult
            {
                FeatureDisabled = false,
                PreviewBlocked = previewBlocked,
                Outcome = outcome,
                PreviewedProposal = approvalGate.PreviewedProposal,
                LastApproval = approvalGate.LastApproval,
                VisionImageAttached = lastVisual?.ImageAttached ?? false,
                VisionCanPoint = lastVisual?.CanPoint ?? false,
                Message = outcome.Message,
            };
        }
        finally
        {
            _activeCoordinators.TryRemove(new KeyValuePair<string, RealtimeSessionCoordinator>(sessionKey, coordinator));
        }
    }

    public async Task<RealtimeVisionCapabilityProbeResult> ProbeVisionCapabilityAsync(
        RealtimeTextTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var opts = _options.CurrentValue;
        if (_emergencyDisabled || !opts.Enabled)
            return RealtimeVisionCapabilityProbeResult.Disabled();

        if (opts.EnableOfflineComboExperiment)
            return new RealtimeVisionCapabilityProbeResult { FailureReason = "offline_combo_no_cloud_vision" };

        var route = request.FrozenLlmRoute;
        var supportsVision = route?.SupportsVision == true;
        var isResponses = string.Equals(route?.Protocol, "responses", StringComparison.OrdinalIgnoreCase);

        if (!supportsVision || !isResponses)
        {
            return new RealtimeVisionCapabilityProbeResult
            {
                Passed = false,
                SupportsVision = supportsVision,
                IsResponsesProtocol = isResponses,
                ProviderId = route?.ProviderId,
                ModelId = route?.ModelId,
                FailureReason = !isResponses ? "responses_protocol_required" : "vision_not_supported",
            };
        }

        var probeRequest = request with
        {
            PreviewOnly = false,
            ExplicitGoal = request.ExplicitGoal ?? new GoalExpectation(IntentGoalKind.VisualLocateAndAct),
        };

        var result = await ExecuteTextTurnAsync(probeRequest, ct);
        var postActionVerified = result.Outcome is { GoalAchieved: true }
            && result.Outcome.CommittedActions.Count > 0;
        var passed = result.VisionImageAttached && result.VisionCanPoint && postActionVerified;

        return new RealtimeVisionCapabilityProbeResult
        {
            Passed = passed,
            SupportsVision = supportsVision,
            IsResponsesProtocol = isResponses,
            ImageAttached = result.VisionImageAttached,
            CanPoint = result.VisionCanPoint,
            PostActionVerified = postActionVerified,
            ProviderId = route?.ProviderId,
            ModelId = route?.ModelId,
            FailureReason = passed ? null : (result.Outcome?.Failure.ToString() ?? result.Message),
            TurnOutcome = result.Outcome,
        };
    }

    public async Task<bool> InterruptSessionAsync(
        string sessionKey,
        InterruptReason reason,
        CancellationToken ct = default)
    {
        if (!_activeCoordinators.TryGetValue(sessionKey, out var coordinator))
            return false;

        await coordinator.InterruptAsync(reason, ct);
        return true;
    }

    public async Task EmergencyDisableAllAsync(CancellationToken ct = default)
    {
        _emergencyDisabled = true;
        foreach (var pair in _activeCoordinators.ToArray())
        {
            await pair.Value.InterruptAsync(InterruptReason.PermissionRevoked, ct);
            _activeCoordinators.TryRemove(pair);
        }
    }

    public static string BuildSessionKey(SessionBinding binding) =>
        $"{binding.WorkspaceId}:{binding.SessionId}:{binding.RunId}:{binding.Window.Handle}";
}
