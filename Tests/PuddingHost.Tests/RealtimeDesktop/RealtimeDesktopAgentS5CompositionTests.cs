using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pudding.Contracts.Computer;
using PuddingAgent.Tools;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingComputer.Connection;
using PuddingHost.Hosting;
using PuddingHost.RealtimeDesktop;
using PuddingPlatform.Services;
using PuddingRealtimeAgent;
using PuddingRuntime.Services.Tools;
using ConnectionObservedControl = PuddingComputer.Connection.ObservedControl;

namespace PuddingHost.Tests.RealtimeDesktop;

[Collection("Pudding application host composition")]
public sealed class RealtimeDesktopAgentS5CompositionTests
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task DesktopChild_CompositionRoot_ResolvesRealtimeDesktopServices_AndDefaultsToDisabled()
    {
        var dataRoot = CreateTempDataRoot("s5-di-default-off");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
                "--urls", "http://0.0.0.0:18089",
            ]);

            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], options));

            var configured = app.Services.GetRequiredService<IOptions<RealtimeDesktopAgentOptions>>().Value;
            Assert.False(configured.Enabled);
            Assert.False(configured.EnableLocalModelExperiment);
            Assert.True(configured.DefaultPreviewMode);
            Assert.Equal("deepseek", configured.PreferredProviderId);
            Assert.Equal("deepseek-flash", configured.PreferredModelId);

            var writeLock = app.Services.GetRequiredService<IWindowWriteLock>();
            Assert.IsType<WindowWriteLockRegistry>(writeLock);
            Assert.Same(writeLock, app.Services.GetRequiredService<IWindowWriteLock>());

            var gatewayFactory = app.Services.GetRequiredService<IRealtimeLlmGatewayFactory>();
            Assert.IsType<ConfiguredResponsesLlmGatewayFactory>(gatewayFactory);

            var prototype = app.Services.GetRequiredService<IRealtimeDesktopPrototypeService>();
            Assert.IsType<RealtimeDesktopPrototypeService>(prototype);
            Assert.False(prototype.IsEnabled);

            var turnResult = await prototype.ExecuteTextTurnAsync(CreateBaseRequest("向下滚动一页", previewOnly: false));
            Assert.True(turnResult.FeatureDisabled);
            Assert.Null(turnResult.Outcome);

            var probeResult = await prototype.ProbeVisionCapabilityAsync(CreateBaseRequest("点击目标项", previewOnly: false));
            Assert.True(probeResult.FeatureDisabled);
            Assert.False(probeResult.Passed);
            Assert.Equal("feature_disabled", probeResult.FailureReason);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            CleanupTempDir(dataRoot);
        }
    }

    [Fact]
    public async Task EnabledPrototype_PreviewMode_ProducesProposalAndStopsWithZeroWritesAndZeroLlmCalls()
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: true);

        // PreviewOnly omitted -> inherits DefaultPreviewMode = true.
        var result = await harness.Service.ExecuteTextTurnAsync(CreateBaseRequest("向下滚动一页", previewOnly: null));

        Assert.False(result.FeatureDisabled);
        Assert.True(result.PreviewBlocked);
        Assert.NotNull(result.PreviewedProposal);
        Assert.Equal("scroll_down", result.PreviewedProposal!.Action);
        Assert.Equal("list_1", result.PreviewedProposal.ElementRef);
        Assert.NotNull(result.LastApproval);
        Assert.True(result.LastApproval!.PreviewMode);
        Assert.Equal("preview_only", result.LastApproval.ReasonCode);
        Assert.NotNull(result.Outcome);
        Assert.False(result.Outcome!.GoalAchieved);
        Assert.True(result.Outcome.UsedLocalRuleOnly);
        Assert.Equal(0, result.Outcome.Usage.ModelRequests);
        Assert.Equal(0, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);
        Assert.Equal(0, harness.Reviewer.ReviewCount);
    }

    [Fact]
    public async Task OfflineCombo_Prototype_RejectsModelOnlyCommandsAndVisionProbe()
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: false,
            enableLocalModel: true, offlineCombo: true);
        var request = CreateBaseRequest("向下翻一页", previewOnly: false);
        var turn = await harness.Service.ExecuteTextTurnAsync(request);
        Assert.Equal(RealtimeSessionPhase.Paused, turn.Outcome!.Phase);
        Assert.Equal(0, turn.Outcome.Usage.ModelRequests);
        var probe = await harness.Service.ProbeVisionCapabilityAsync(request);
        Assert.False(probe.Passed);
        Assert.Equal("offline_combo_no_cloud_vision", probe.FailureReason);
        Assert.Equal(0, harness.Worker.WriteCalls);
        Assert.Empty(harness.RequestedRoutes);
        Assert.Equal(0, harness.HttpHandler.CallCount);
    }

    [Fact]
    public async Task M4LocalModel_Prototype_PreviewThenApprovedExecution_NoCloud()
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: true, enableLocalModel: true);
        var preview = await harness.Service.ExecuteTextTurnAsync(CreateBaseRequest("向下翻一页", previewOnly: null));
        Assert.True(preview.PreviewBlocked);
        Assert.Equal("local_model", preview.PreviewedProposal?.Source);
        Assert.Equal(0, harness.Worker.WriteCalls);

        var result = await harness.Service.ExecuteTextTurnAsync(
            CreateBaseRequest("向下翻一页", previewOnly: false, runId: "m4-local-exec"));
        Assert.True(result.Outcome!.GoalAchieved, result.Message);
        Assert.Equal(1, result.Outcome.Usage.LocalModelRequests);
        Assert.Equal(ApprovalOutcome.Approved, result.LastApproval?.Outcome);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);
    }

    [Fact]
    public async Task EnabledPrototype_LocalShortCommands_ExecuteWithZeroLlmCalls_ThroughToolApproval_AndVerifyPostAction()
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: true, approvalDecision: ToolApprovalDecision.Approved);

        // 1) Local scroll command
        var scrollResult = await harness.Service.ExecuteTextTurnAsync(
            CreateBaseRequest("向下滚动一页", previewOnly: false));

        Assert.False(scrollResult.FeatureDisabled);
        Assert.False(scrollResult.PreviewBlocked);
        Assert.NotNull(scrollResult.Outcome);
        Assert.True(scrollResult.Outcome!.GoalAchieved, scrollResult.Outcome.Message);
        Assert.True(scrollResult.Outcome.UsedLocalRuleOnly);
        Assert.Equal(0, scrollResult.Outcome.Usage.ModelRequests);
        Assert.Equal(0, scrollResult.Outcome.Usage.OutboundImages);
        Assert.Single(scrollResult.Outcome.CommittedActions);
        Assert.Equal("scroll_down", scrollResult.Outcome.CommittedActions[0].Action);
        Assert.Equal(ApprovalOutcome.Approved, scrollResult.LastApproval?.Outcome);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);
        Assert.True(harness.Reviewer.ReviewCount >= 1);

        // 2) Local text self-correction ("周报改月报，先别提交")
        var textResult = await harness.Service.ExecuteTextTurnAsync(
            CreateBaseRequest("在搜索框输入周报……改成月报，先别提交", previewOnly: false, runId: "run-2"));

        Assert.NotNull(textResult.Outcome);
        Assert.True(textResult.Outcome!.GoalAchieved, textResult.Outcome.Message);
        Assert.True(textResult.Outcome.UsedLocalRuleOnly);
        Assert.Equal(0, textResult.Outcome.Usage.ModelRequests);
        Assert.Equal("月报", harness.Worker.SearchBoxValue);
        Assert.DoesNotContain("周报", harness.Worker.WrittenTexts);
        Assert.False(harness.Worker.Submitted);
        Assert.Equal(2, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);
    }

    [Theory]
    [InlineData(ToolApprovalDecision.Denied)]
    [InlineData(ToolApprovalDecision.NeedHuman)]
    public async Task EnabledPrototype_ToolApprovalRejection_StopsImmediatelyWithZeroWrites(ToolApprovalDecision decision)
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: false, approvalDecision: decision);

        var result = await harness.Service.ExecuteTextTurnAsync(
            CreateBaseRequest("向下滚动一页", previewOnly: false));

        Assert.False(result.FeatureDisabled);
        Assert.NotNull(result.Outcome);
        Assert.False(result.Outcome!.GoalAchieved);
        Assert.Equal(FailureClassification.AuthorizationDenied, result.Outcome.Failure);
        Assert.Empty(result.Outcome.CommittedActions);
        Assert.NotNull(result.LastApproval);
        Assert.Equal(ApprovalOutcome.Rejected, result.LastApproval!.Outcome);
        Assert.Equal(decision, result.LastApproval.Decision);
        Assert.Equal(0, harness.Worker.WriteCalls);
    }

    [Fact]
    public async Task EnabledPrototype_DeepSeekFlashVision_SendsToolImagesOverResponsesWire_ActsAndVerifiesChange()
    {
        const string sseResponse =
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"正在根据窗口截图定位目标项\"}\n\n" +
            "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_vis_1\",\"name\":\"computer_act\",\"arguments\":\"\"}}\n\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"{\\\"action\\\":\\\"image_click\\\",\\\"target_id\\\":1}\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_vis_1\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_vis_1\",\"name\":\"computer_act\",\"arguments\":\"{\\\"action\\\":\\\"image_click\\\",\\\"target_id\\\":1}\"}],\"usage\":{\"input_tokens\":120,\"output_tokens\":18}}}\n\n";

        using var harness = new PrototypeHarness(
            enabled: true,
            defaultPreviewMode: false,
            approvalDecision: ToolApprovalDecision.Approved,
            httpResponseFactory: _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseResponse, Encoding.UTF8, "text/event-stream"),
            });

        var request = CreateBaseRequest(
            "点选图中的目标项",
            previewOnly: false,
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "responses", ["vision"]),
            explicitGoal: new GoalExpectation(
                IntentGoalKind.VisualLocateAndAct,
                ExpectedVisibleControlName: "目标项",
                ExpectedState: "selected"));

        var probe = await harness.Service.ProbeVisionCapabilityAsync(request);

        Assert.False(probe.FeatureDisabled);
        Assert.True(probe.Passed, $"Vision probe failed: {probe.FailureReason}");
        Assert.True(probe.SupportsVision);
        Assert.True(probe.IsResponsesProtocol);
        Assert.True(probe.ImageAttached);
        Assert.True(probe.CanPoint);
        Assert.True(probe.PostActionVerified);
        Assert.Equal("deepseek", probe.ProviderId);
        Assert.Equal("deepseek-flash", probe.ModelId);
        Assert.NotNull(probe.TurnOutcome);
        Assert.Equal(1, probe.TurnOutcome!.Usage.ModelRequests);
        Assert.Equal(2, probe.TurnOutcome.Usage.OutboundImages);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.True(harness.Worker.VisualTargetSelected);

        // Wire-level verification on the actual ResponsesLlmGateway HTTP request body.
        Assert.Equal(1, harness.HttpHandler.CallCount);
        var wireBody = JsonNode.Parse(harness.HttpHandler.Bodies.Single())!.AsObject();
        Assert.Equal("deepseek-flash", wireBody["model"]!.GetValue<string>());
        Assert.True(wireBody["stream"]!.GetValue<bool>());

        var functionOutputs = wireBody["input"]!.AsArray()
            .OfType<JsonObject>()
            .Where(n => string.Equals((string?)n["type"], "function_call_output", StringComparison.Ordinal))
            .ToArray();
        var toolOutput = Assert.Single(functionOutputs);
        var outputParts = toolOutput["output"]!.AsArray();
        var imageParts = outputParts
            .OfType<JsonObject>()
            .Where(n => string.Equals((string?)n["type"], "input_image", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, imageParts.Length);
        Assert.All(imageParts, img => Assert.StartsWith("data:image/png;base64,", img["image_url"]!.GetValue<string>(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task VisionCapabilityCheck_RejectsNonResponsesOrNonVisionModel_AndNeverSilentlySwitchesOn429()
    {
        using var harness = new PrototypeHarness(
            enabled: true,
            defaultPreviewMode: false,
            approvalDecision: ToolApprovalDecision.Approved,
            httpResponseFactory: _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json"),
            });

        // 1) Protocol != responses -> rejected before any HTTP call
        var nonResponses = await harness.Service.ProbeVisionCapabilityAsync(CreateBaseRequest(
            "点击目标项",
            previewOnly: false,
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "openai", ["vision"])));

        Assert.False(nonResponses.Passed);
        Assert.False(nonResponses.IsResponsesProtocol);
        Assert.Equal("responses_protocol_required", nonResponses.FailureReason);
        Assert.Equal(0, harness.HttpHandler.CallCount);
        Assert.Equal(0, harness.Worker.WriteCalls);

        // 2) SupportsVision == false -> rejected before any HTTP call
        var nonVision = await harness.Service.ProbeVisionCapabilityAsync(CreateBaseRequest(
            "点击目标项",
            previewOnly: false,
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-chat", "responses", [])));

        Assert.False(nonVision.Passed);
        Assert.False(nonVision.SupportsVision);
        Assert.Equal("vision_not_supported", nonVision.FailureReason);
        Assert.Equal(0, harness.HttpHandler.CallCount);

        // 3) 429 rate limit on deepseek-flash -> pauses cleanly, 1 call to deepseek only, NEVER silently switches provider
        var rateLimited = await harness.Service.ExecuteTextTurnAsync(CreateBaseRequest(
            "点选图中的目标项",
            previewOnly: false,
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "responses", ["vision"]),
            explicitGoal: new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "目标项")));

        Assert.NotNull(rateLimited.Outcome);
        Assert.False(rateLimited.Outcome!.GoalAchieved);
        Assert.Equal(RealtimeSessionPhase.Paused, rateLimited.Outcome.Phase);
        Assert.Equal(FailureClassification.ModelError, rateLimited.Outcome.Failure);
        Assert.Equal(1, harness.HttpHandler.CallCount);
        Assert.Equal(["deepseek/deepseek-flash"], harness.RequestedRoutes);
        Assert.Equal(0, harness.Worker.WriteCalls);
    }

    [Fact]
    public async Task SubAgent_WindowWriteLock_AndEmergencyDisable_EnforceGuardrails()
    {
        using var harness = new PrototypeHarness(enabled: true, defaultPreviewMode: false, approvalDecision: ToolApprovalDecision.Approved);

        // 1) Sub-agent cannot start or inherit a window session
        var subAgentReq = CreateBaseRequest("向下滚动一页", previewOnly: false) with
        {
            Binding = CreateBinding(isSubAgent: true),
        };
        var subAgentResult = await harness.Service.ExecuteTextTurnAsync(subAgentReq);
        Assert.Null(subAgentResult.Outcome);
        Assert.Contains("子代理", subAgentResult.Message);
        Assert.Equal(0, harness.Worker.WriteCalls);

        // 2) Concurrent normal Agent Loop holding the window write lock blocks realtime write
        using (var heldLease = await harness.WriteLock.TryAcquireAsync(55, "normal-agent-loop-run", CancellationToken.None))
        {
            Assert.NotNull(heldLease);
            var blocked = await harness.Service.ExecuteTextTurnAsync(CreateBaseRequest("向下滚动一页", previewOnly: false));
            Assert.NotNull(blocked.Outcome);
            Assert.False(blocked.Outcome!.GoalAchieved);
            Assert.Equal(FailureClassification.WindowRejected, blocked.Outcome.Failure);
            Assert.Equal(0, harness.Worker.WriteCalls);
        }

        // 3) Emergency disable immediately turns off the prototype entry point
        await harness.Service.EmergencyDisableAllAsync();
        Assert.False(harness.Service.IsEnabled);
        var afterDisable = await harness.Service.ExecuteTextTurnAsync(CreateBaseRequest("向下滚动一页", previewOnly: false));
        Assert.True(afterDisable.FeatureDisabled);
        Assert.Equal(0, harness.Worker.WriteCalls);
    }

    private static SessionBinding CreateBinding(string runId = "run-1", bool isSubAgent = false) =>
        new(
            WorkspaceId: "ws-realtime-m2",
            SessionId: "sess-realtime-m2",
            AgentInstanceId: "agent-realtime-m2",
            RunId: runId,
            Window: new WindowIdentity(Handle: 55, Pid: 12, StartedUtc: DateTimeOffset.FromUnixTimeSeconds(111), ThreadId: 4),
            IsSubAgent: isSubAgent);

    private static RealtimeTextTurnRequest CreateBaseRequest(
        string instruction,
        bool? previewOnly,
        string runId = "run-1",
        RealtimeCapabilities capabilities = RealtimeCapabilities.LocalControlOnly,
        LlmRouteSnapshot? frozenRoute = null,
        GoalExpectation? explicitGoal = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new RealtimeTextTurnRequest
        {
            Binding = CreateBinding(runId),
            UserId = "user-m2",
            Instruction = instruction,
            Grant = new CapabilityGrant("grant-1", capabilities, now.AddSeconds(-1), now.AddMinutes(3)),
            PreviewOnly = previewOnly,
            FrozenLlmRoute = frozenRoute,
            ExplicitGoal = explicitGoal,
        };
    }

    private static string CreateTempDataRoot(string prefix) =>
        Path.Combine(Path.GetTempPath(), "PuddingAgent", $"{prefix}-{Guid.NewGuid():N}");

    private static void CleanupTempDir(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private sealed class PrototypeHarness : IDisposable
    {
        private readonly string _dataRoot;

        public SyntheticWindowWorker Worker { get; } = new();
        public CapturingHttpHandler HttpHandler { get; }
        public StubApprovalReviewer Reviewer { get; }
        public WindowWriteLockRegistry WriteLock { get; } = new();
        public List<string> RequestedRoutes { get; } = [];
        public RealtimeDesktopPrototypeService Service { get; }

        public PrototypeHarness(
            bool enabled,
            bool defaultPreviewMode,
            ToolApprovalDecision approvalDecision = ToolApprovalDecision.Approved,
            Func<HttpRequestMessage, HttpResponseMessage>? httpResponseFactory = null,
            bool enableLocalModel = false,
            bool offlineCombo = false)
        {
            _dataRoot = CreateTempDataRoot("s5-proto");
            var dataPaths = PuddingDataRootBootstrapper.Bootstrap(_dataRoot);

            var visionStorage = new VisionArtifactStorageService(dataPaths, NullLogger<VisionArtifactStorageService>.Instance);
            var visualResolver = new VisualArtifactResolverBridge(visionStorage);

            var windowSession = new ComputerWindowSession(Worker, TimeProvider.System);
            var snapshotTool = new ComputerSnapshotTool(windowSession, visionStorage);
            var actTool = new ComputerActTool(windowSession);

            Reviewer = new StubApprovalReviewer(approvalDecision);
            var approvalService = new InMemoryToolApprovalService(Reviewer, TimeProvider.System);

            HttpHandler = new CapturingHttpHandler(httpResponseFactory);
            var gatewayFactory = new DirectTestResponsesGatewayFactory(HttpHandler, visualResolver, RequestedRoutes);

            var options = new StaticOptionsMonitor(new RealtimeDesktopAgentOptions
            {
                Enabled = enabled,
                DefaultPreviewMode = defaultPreviewMode,
                EnableLocalModelExperiment = enableLocalModel,
                EnableOfflineComboExperiment = offlineCombo,
            });

            Service = new RealtimeDesktopPrototypeService(
                options,
                snapshotTool,
                actTool,
                approvalService,
                gatewayFactory,
                WriteLock,
                visionStorage,
                TimeProvider.System);
        }

        public void Dispose() => CleanupTempDir(_dataRoot);
    }

    private sealed class StaticOptionsMonitor(RealtimeDesktopAgentOptions value) : IOptionsMonitor<RealtimeDesktopAgentOptions>
    {
        public RealtimeDesktopAgentOptions CurrentValue => value;
        public RealtimeDesktopAgentOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<RealtimeDesktopAgentOptions, string?> listener) => null;
    }

    private sealed class StubApprovalReviewer(ToolApprovalDecision decision) : IToolApprovalReviewer
    {
        public int ReviewCount { get; private set; }

        public Task<ToolApprovalReviewResult> ReviewAsync(
            ToolApprovalTicketRequest request,
            ToolApprovalIdentity identity,
            ToolDescriptor descriptor,
            CancellationToken ct = default)
        {
            ReviewCount++;
            return Task.FromResult(new ToolApprovalReviewResult
            {
                Decision = decision,
                DecisionReason = $"stub:{decision}",
                AllowedScope = ToolApprovalScope.Once,
                RequiresHumanAuthorization = decision != ToolApprovalDecision.Approved,
                ReviewerModel = "stub-reviewer",
            });
        }
    }

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage>? factory) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            if (factory is not null)
                return factory(request);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_empty\",\"status\":\"completed\",\"output\":[]}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        }
    }

    private sealed class DirectTestResponsesGatewayFactory(
        HttpMessageHandler handler,
        IVisualArtifactResolver resolver,
        List<string> requestedRoutes) : IRealtimeLlmGatewayFactory
    {
        public Task<ILlmGateway> CreateResponsesGatewayAsync(
            string workspaceId,
            LlmRouteSnapshot frozenRoute,
            CancellationToken ct = default)
        {
            requestedRoutes.Add($"{frozenRoute.ProviderId}/{frozenRoute.ModelId}");
            var gateway = new ResponsesLlmGateway(
                new HttpClient(handler, disposeHandler: false),
                new PuddingCode.Models.LlmOptions("https://api.deepseek.com/v1", "test-key", frozenRoute.ModelId, MaxTokens: 512))
            {
                WorkspaceId = workspaceId,
                VisualArtifactResolver = frozenRoute.SupportsVision ? resolver : null,
                VisionPolicy = frozenRoute.VisionPolicy,
                ProviderId = frozenRoute.ProviderId,
                CredentialEpoch = "default",
            };
            return Task.FromResult<ILlmGateway>(gateway);
        }
    }

    private sealed class SyntheticWindowWorker : IComputerWorker
    {
        public int WriteCalls { get; private set; }
        public int ScrollOffset { get; private set; }
        public string SearchBoxValue { get; private set; } = "";
        public bool Submitted { get; private set; }
        public bool VisualTargetSelected { get; private set; }
        public List<string> WrittenTexts { get; } = [];

        public Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
        {
            if (request.Action is null)
            {
                var box = new PhysicalRect(0, 0, 1, 1);
                var stamp = new WindowStamp(55, 12, 111, 4, new PhysicalRect(0, 0, 400, 240), 96);

                if (request.Visual)
                {
                    var visualStamp = new WindowStamp(55, 12, 111, 4, box, 96);
                    var map = new WindowImageMap(
                        box,
                        box,
                        new byte[WindowImageMap.Digest],
                        [new WindowImageTarget(1, 0, 0)]);
                    return Task.FromResult(new WorkerReply(
                        ComputerCompletion.Verified,
                        Window: visualStamp,
                        Controls: [],
                        Png: OneByOnePng,
                        Width: 1,
                        Height: 1,
                        Map: map,
                        Marked: OneByOnePng));
                }

                var firstItemName = ScrollOffset == 0 ? "第 1 条记录" : "第 21 条记录";
                ConnectionObservedControl[] controls =
                [
                    new(
                        new ControlRow("list_1", null, "List", "记录列表", null, $"scroll:{ScrollOffset}/100", false, ["scroll_down", "scroll_up"]),
                        "rt-list-1",
                        $"fp-list-{ScrollOffset}"),
                    new(
                        new ControlRow("item_top", "list_1", "ListItem", firstItemName, null, "visible", false, ["select"]),
                        "rt-item-top",
                        $"fp-item-{ScrollOffset}"),
                    new(
                        new ControlRow("edit_search", null, "Edit", "搜索框", SearchBoxValue, "enabled", false, ["set_value"]),
                        "rt-edit-search",
                        $"fp-search-{SearchBoxValue}"),
                    new(
                        new ControlRow("row_target", "list_1", "ListItem", "目标项", null, VisualTargetSelected ? "selected" : "unselected", false, ["select"]),
                        "rt-row-target",
                        $"fp-target-{VisualTargetSelected}"),
                ];

                return Task.FromResult(new WorkerReply(
                    ComputerCompletion.Verified,
                    Window: stamp,
                    Controls: controls));
            }

            WriteCalls++;
            switch (request.Action)
            {
                case "scroll_down":
                    ScrollOffset = Math.Min(100, ScrollOffset + 20);
                    return Task.FromResult(new WorkerReply(ComputerCompletion.Verified));

                case "scroll_up":
                    ScrollOffset = Math.Max(0, ScrollOffset - 20);
                    return Task.FromResult(new WorkerReply(ComputerCompletion.Verified));

                case "set_value":
                    SearchBoxValue = request.Text ?? "";
                    WrittenTexts.Add(SearchBoxValue);
                    return Task.FromResult(new WorkerReply(ComputerCompletion.Verified));

                case "image_click":
                    if (request.Point is { X: 0, Y: 0 })
                    {
                        VisualTargetSelected = true;
                        return Task.FromResult(new WorkerReply(ComputerCompletion.Dispatched));
                    }
                    return Task.FromResult(WorkerReply.Block("invalid_image_target"));

                default:
                    return Task.FromResult(WorkerReply.Block("unsupported_action"));
            }
        }
    }
}
