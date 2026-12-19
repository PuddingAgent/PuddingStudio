using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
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
using PuddingSpeech;
using ConnectionObservedControl = PuddingComputer.Connection.ObservedControl;

namespace PuddingHost.Tests.RealtimeDesktop;

[Collection("Pudding application host composition")]
public sealed class RealtimeDesktopM4ChangeDetectionTests
{
    private const int ThumbW = 32;
    private const int ThumbH = 18;

    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void Options_DefaultToChangeDetectionDisabled_PreservingOnDemandObservation()
    {
        var defaults = new RealtimeDesktopAgentOptions();
        Assert.False(defaults.Enabled);
        Assert.False(defaults.EnableChangeDetectionExperiment);
        Assert.False(defaults.CreateChangeDetectionOptions().Enabled);

        using var harness = new M4HostHarness(enabled: true, enableChangeDetection: false);
        var created = harness.Hub.CreateSession(CreateSessionRequest());
        Assert.True(created.Accepted);

        var baseFrame = MakeFrame(1, 220);
        Assert.False(harness.Hub.TrySubmitCandidateThumbnail(created.SessionId!, baseFrame));

        var tick = harness.Hub.EvaluateObservationTick(created.SessionId!, baseFrame);
        Assert.NotNull(tick);
        Assert.False(tick!.ChangeDetectionEnabled);
        Assert.True(tick.ShouldReobserve);
        Assert.Equal(0, harness.Worker.ObserveCalls);
    }

    [Fact]
    public async Task SessionHub_ChangeDetectionExperiment_FiltersBlinksAndAnimations_NeverCallsSnapshotOrRefreshesGrant_AndPreservesStop()
    {
        using var harness = new M4HostHarness(enabled: true, enableChangeDetection: true);
        var created = harness.Hub.CreateSession(CreateSessionRequest());
        Assert.True(created.Accepted);
        var sessionId = created.SessionId!;

        // 1. Baseline init
        var basePixels = MakeUniform(225);
        var init = harness.Hub.EvaluateObservationTick(sessionId, new ThumbnailFrame(1, DefaultWindow(), TimeSpan.Zero, ThumbW, ThumbH, basePixels));
        Assert.NotNull(init);
        Assert.True(init!.ChangeDetectionEnabled);
        Assert.False(init.ShouldReobserve);
        Assert.Equal(ChangeDetectionOutcome.BaselineInitialized, init.Decision?.Outcome);

        // 2. Push 10 rapid candidate frames -> only latest (#11, blinking caret) is evaluated, 9 dropped.
        var caretPixels = (byte[])basePixels.Clone();
        caretPixels[(4 * ThumbW) + 6] = 20;
        caretPixels[(5 * ThumbW) + 6] = 20;
        for (var i = 0; i < 10; i++)
        {
            var replaced = harness.Hub.TrySubmitCandidateThumbnail(
                sessionId,
                new ThumbnailFrame(2 + i, DefaultWindow(), TimeSpan.FromMilliseconds(10 * i), ThumbW, ThumbH, caretPixels));
            Assert.Equal(i > 0, replaced);
        }

        var blinkTick = harness.Hub.EvaluateObservationTick(sessionId);
        Assert.NotNull(blinkTick);
        Assert.False(blinkTick!.ShouldReobserve);
        Assert.Equal(ChangeDetectionOutcome.CursorBlinkFiltered, blinkTick.Decision?.Outcome);
        Assert.Equal(11, blinkTick.Decision?.EvaluatedSequenceId);
        Assert.Equal(9, blinkTick.DroppedCandidateFrames);

        // 3. Corner local animation (4x4 box outside target region) -> filtered.
        var animPixels = (byte[])basePixels.Clone();
        FillRect(animPixels, 27, 13, 4, 4, 50);
        var animTick = harness.Hub.EvaluateObservationTick(
            sessionId,
            new ThumbnailFrame(12, DefaultWindow(), TimeSpan.FromMilliseconds(200), ThumbW, ThumbH, animPixels),
            activeTargetRegion: new ThumbnailRect(2, 2, 6, 4));
        Assert.NotNull(animTick);
        Assert.False(animTick!.ShouldReobserve);
        Assert.Equal(ChangeDetectionOutcome.LocalAnimationFiltered, animTick.Decision?.Outcome);

        // 4. Real significant change -> ShouldReobserve=true, still ZERO snapshot tool calls until actual turn runs!
        var changedPixels = (byte[])basePixels.Clone();
        FillRect(changedPixels, 2, 2, 24, 12, 40);
        var changeTick = harness.Hub.EvaluateObservationTick(
            sessionId,
            new ThumbnailFrame(13, DefaultWindow(), TimeSpan.FromMilliseconds(300), ThumbW, ThumbH, changedPixels));
        Assert.NotNull(changeTick);
        Assert.True(changeTick!.ShouldReobserve);
        Assert.Equal(ChangeDetectionOutcome.SignificantVisualChange, changeTick.Decision?.Outcome);

        // Hard §5 boundary check: ZERO ComputerSnapshotTool / Worker calls, ZERO HTTP LLM calls!
        Assert.Equal(0, harness.Worker.ObserveCalls);
        Assert.Equal(0, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);

        // 5. Real action executes through ComputerSnapshotTool + ComputerActTool (WindowDriver still verifies) and is NEVER dropped.
        var turn = await harness.Hub.SubmitInstructionAsync(
            sessionId,
            new RealtimeVoiceTurnSubmission("向下滚动一页"));
        Assert.True(turn.Outcome?.GoalAchieved);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.True(harness.Worker.ObserveCalls >= 2); // initial + post-action verify

        // 6. Stop signal is NEVER dropped even after overwriting candidate frames.
        for (var i = 0; i < 8; i++)
            harness.Hub.TrySubmitCandidateThumbnail(sessionId, MakeFrame(20 + i, 150));

        var stopAck = await harness.Hub.StopSessionAsync(sessionId, InterruptReason.GlobalHotkeyStop);
        Assert.NotNull(stopAck);
        Assert.True(stopAck!.DispatchClosed);
    }

    private static WindowIdentity DefaultWindow() =>
        new(Handle: 55, Pid: 12, StartedUtc: new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero), ThreadId: 4);

    private static CreateRealtimeDesktopSessionRequest CreateSessionRequest()
    {
        var now = DateTimeOffset.UtcNow;
        return new CreateRealtimeDesktopSessionRequest
        {
            Binding = new SessionBinding("default", "chat-m4", "agent-m4", "run-m4", DefaultWindow()),
            UserId = "user-m4",
            Grant = new CapabilityGrant("grant-m4", RealtimeCapabilities.FullWithVisionCloud, now, now.AddMinutes(3)),
            PreviewOnly = false,
            AutoSubmitApprovalTicket = true,
        };
    }

    private static ThumbnailFrame MakeFrame(long seq, byte luma) =>
        new(seq, DefaultWindow(), TimeSpan.FromMilliseconds(seq * 10), ThumbW, ThumbH, MakeUniform(luma));

    private static byte[] MakeUniform(byte value)
    {
        var buf = new byte[ThumbW * ThumbH];
        Array.Fill(buf, value);
        return buf;
    }

    private static void FillRect(byte[] pixels, int x, int y, int width, int height, byte value)
    {
        for (var ry = y; ry < y + height && ry < ThumbH; ry++)
        {
            for (var rx = x; rx < x + width && rx < ThumbW; rx++)
                pixels[(ry * ThumbW) + rx] = value;
        }
    }

    private sealed class M4HostHarness : IDisposable
    {
        private readonly string _dataRoot;
        public M4SyntheticWorker Worker { get; } = new();
        public CapturingHttpHandler HttpHandler { get; } = new();
        public RealtimeDesktopSessionHub Hub { get; }

        public M4HostHarness(bool enabled, bool enableChangeDetection)
        {
            _dataRoot = Path.Combine(Path.GetTempPath(), "pudding-m4-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dataRoot);
            var dataPaths = PuddingDataRootBootstrapper.Bootstrap(_dataRoot);
            var visionStorage = new VisionArtifactStorageService(dataPaths, NullLogger<VisionArtifactStorageService>.Instance);
            var visualResolver = new VisualArtifactResolverBridge(visionStorage);

            var windowSession = new ComputerWindowSession(Worker, TimeProvider.System);
            var snapshotTool = new ComputerSnapshotTool(windowSession, visionStorage);
            var actTool = new ComputerActTool(windowSession);
            var approvalService = new InMemoryToolApprovalService(new ApproveAllReviewer(), TimeProvider.System);
            var gatewayFactory = new DirectResponsesGatewayFactory(HttpHandler, visualResolver);
            var writeLock = new WindowWriteLockRegistry();

            var options = new StaticOptionsMonitor(new RealtimeDesktopAgentOptions
            {
                Enabled = enabled,
                DefaultPreviewMode = false,
                EnableChangeDetectionExperiment = enableChangeDetection,
            });

            Hub = new RealtimeDesktopSessionHub(
                options,
                snapshotTool,
                actTool,
                approvalService,
                gatewayFactory,
                writeLock,
                visionStorage,
                new StubSpeechRecognizerFactory(),
                TimeProvider.System);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true); }
            catch { }
        }
    }

    private sealed class StaticOptionsMonitor(RealtimeDesktopAgentOptions value) : IOptionsMonitor<RealtimeDesktopAgentOptions>
    {
        public RealtimeDesktopAgentOptions CurrentValue => value;
        public RealtimeDesktopAgentOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<RealtimeDesktopAgentOptions, string?> listener) => null;
    }

    private sealed class StubSpeechRecognizerFactory : IRealtimeDesktopSpeechRecognizerFactory
    {
        public Task<IStreamingSpeechRecognizer> CreateRecognizerAsync(CancellationToken ct = default) =>
            Task.FromResult<IStreamingSpeechRecognizer>(new EmptySpeechRecognizer());

        private sealed class EmptySpeechRecognizer : IStreamingSpeechRecognizer
        {
            public async IAsyncEnumerable<TranscriptSegment> RecognizePcmAsync(
                IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
                string? language = null,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                await Task.CompletedTask;
                yield break;
            }
        }
    }

    private sealed class ApproveAllReviewer : IToolApprovalReviewer
    {
        public Task<ToolApprovalReviewResult> ReviewAsync(
            ToolApprovalTicketRequest request,
            ToolApprovalIdentity identity,
            ToolDescriptor descriptor,
            CancellationToken ct = default) =>
            Task.FromResult(new ToolApprovalReviewResult
            {
                Decision = ToolApprovalDecision.Approved,
                DecisionReason = "m4-test-approved",
                AllowedScope = ToolApprovalScope.Once,
                RequiresHumanAuthorization = false,
                ReviewerModel = "stub",
            });
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_m4\",\"status\":\"completed\",\"output\":[]}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            });
        }
    }

    private sealed class DirectResponsesGatewayFactory(
        HttpMessageHandler handler,
        IVisualArtifactResolver resolver) : IRealtimeLlmGatewayFactory
    {
        public Task<ILlmGateway> CreateResponsesGatewayAsync(
            string workspaceId,
            LlmRouteSnapshot frozenRoute,
            CancellationToken ct = default)
        {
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

    private sealed class M4SyntheticWorker : IComputerWorker
    {
        public int ObserveCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public int ScrollOffset { get; private set; }

        public Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
        {
            if (request.Action is null)
            {
                ObserveCalls++;
                var stamp = new WindowStamp(55, 12, 111, 4, new PhysicalRect(0, 0, 400, 240), 96);
                var firstItem = ScrollOffset == 0 ? "第 1 条记录" : "第 21 条记录";
                ConnectionObservedControl[] controls =
                [
                    new(new ControlRow("list_1", null, "List", "记录列表", null, $"scroll:{ScrollOffset}/100", false, ["scroll_down", "scroll_up"]), "rt-list-1", $"fp-list-{ScrollOffset}"),
                    new(new ControlRow("item_top", "list_1", "ListItem", firstItem, null, "visible", false, ["select"]), "rt-item-top", $"fp-item-{ScrollOffset}"),
                ];
                return Task.FromResult(new WorkerReply(ComputerCompletion.Verified, Window: stamp, Controls: controls, Png: OneByOnePng, Width: 1, Height: 1));
            }

            WriteCalls++;
            if (request.Action == "scroll_down")
            {
                ScrollOffset = Math.Min(100, ScrollOffset + 20);
                return Task.FromResult(new WorkerReply(ComputerCompletion.Verified));
            }

            return Task.FromResult(WorkerReply.Block("unsupported_action"));
        }
    }
}
