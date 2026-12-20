using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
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
using PuddingSpeech;
using ConnectionObservedControl = PuddingComputer.Connection.ObservedControl;

namespace PuddingHost.Tests.RealtimeDesktop;

[Collection("Pudding application host composition")]
public sealed class RealtimeDesktopM4ReadOnlySamplerTests
{
    private const int ThumbW = 32;
    private const int ThumbH = 18;

    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task Options_AndCompositionRoot_DefaultToReadOnlySamplerDisabled_CreatingZeroSamplers()
    {
        var defaults = new RealtimeDesktopAgentOptions();
        Assert.False(defaults.Enabled);
        Assert.False(defaults.EnableChangeDetectionExperiment);
        Assert.False(defaults.EnableReadOnlySamplerExperiment);
        Assert.False(defaults.CreateReadOnlySamplerOptions().Enabled);

        // Verify DI composition root resolves IRealtimeReadOnlyFrameSourceFactory and keeps experiment OFF by default.
        var dataRoot = Path.Combine(Path.GetTempPath(), "pudding-m4-2-di", Guid.NewGuid().ToString("N"));
        try
        {
            var hostOptions = PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
                "--urls", "http://0.0.0.0:18090",
            ]);

            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], hostOptions));
            var configured = app.Services.GetRequiredService<IOptions<RealtimeDesktopAgentOptions>>().Value;
            Assert.False(configured.EnableReadOnlySamplerExperiment);
            Assert.False(configured.EnableOfflineComboExperiment);
            var factory = app.Services.GetRequiredService<IRealtimeReadOnlyFrameSourceFactory>();
            Assert.IsType<ProcessReadOnlyWindowFrameSourceFactory>(factory);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            try { if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, recursive: true); }
            catch { }
        }

        // Hub with feature enabled but M4-2 switch OFF -> 0 sampler created, 0 worker calls.
        using var harness = new M4SamplerHostHarness(enabled: true, enableReadOnlySampler: false);
        var created = harness.Hub.CreateSession(CreateSessionRequest());
        Assert.True(created.Accepted);
        Assert.Equal(0, harness.FrameSourceFactory.CreateCount);
        Assert.Equal(ReadOnlySamplerState.Disabled, harness.Hub.GetReadOnlySamplerState(created.SessionId!));

        var step = await harness.Hub.RunReadOnlySamplerStepAsync(created.SessionId!);
        Assert.NotNull(step);
        Assert.False(step!.Sampled);
        Assert.True(step.Stopped);
        Assert.Equal(ReadOnlySamplerState.Disabled, step.State);
        Assert.Equal(0, harness.Worker.ObserveCalls);
    }

    [Fact]
    public async Task SessionHub_ReadOnlySamplerExperiment_OnlyReportsChanges_NeverCallsSnapshotOrRefreshesGrant_StopsOnCrossWindow_AndPreservesActionsAndStop()
    {
        var basePixels = MakeUniform(225);
        var caretPixels = (byte[])basePixels.Clone();
        caretPixels[(4 * ThumbW) + 6] = 20;
        caretPixels[(5 * ThumbW) + 6] = 20;

        var animPixels = (byte[])basePixels.Clone();
        FillRect(animPixels, 27, 13, 4, 4, 50);

        var changedPixels = (byte[])basePixels.Clone();
        FillRect(changedPixels, 2, 2, 24, 12, 40);

        var win = DefaultWindow();
        var foreignWin = win with { Handle = 9999 };
        var queue = new Queue<ReadOnlySampleCaptureResult>(
        [
            ReadOnlySampleCaptureResult.Ok(new ThumbnailFrame(1, win, TimeSpan.FromMilliseconds(5), ThumbW, ThumbH, basePixels), win),
            ReadOnlySampleCaptureResult.Ok(new ThumbnailFrame(2, win, TimeSpan.FromMilliseconds(10), ThumbW, ThumbH, caretPixels), win),
            ReadOnlySampleCaptureResult.Ok(new ThumbnailFrame(3, win, TimeSpan.FromMilliseconds(15), ThumbW, ThumbH, animPixels), win),
            ReadOnlySampleCaptureResult.Ok(new ThumbnailFrame(4, win, TimeSpan.FromMilliseconds(20), ThumbW, ThumbH, changedPixels), win),
            ReadOnlySampleCaptureResult.Ok(new ThumbnailFrame(5, foreignWin, TimeSpan.FromMilliseconds(25), ThumbW, ThumbH, changedPixels), foreignWin),
        ]);

        using var harness = new M4SamplerHostHarness(
            enabled: true,
            enableReadOnlySampler: true,
            captureHandler: (_, _) => Task.FromResult(queue.Dequeue()));

        var created = harness.Hub.CreateSession(CreateSessionRequest());
        Assert.True(created.Accepted);
        var sessionId = created.SessionId!;
        Assert.Equal(1, harness.FrameSourceFactory.CreateCount);

        // 1. Baseline, caret blink, and corner animation -> all suppressed (only reports changes)
        var s1 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.True(s1!.Sampled);
        Assert.False(s1.ChangeReported);

        var s2 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.True(s2!.Sampled);
        Assert.False(s2.ChangeReported);
        Assert.Equal(ChangeDetectionOutcome.CursorBlinkFiltered, s2.Decision?.Outcome);

        var s3 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId, activeTargetRegion: new ThumbnailRect(2, 2, 6, 4));
        Assert.True(s3!.Sampled);
        Assert.False(s3.ChangeReported);
        Assert.Equal(ChangeDetectionOutcome.LocalAnimationFiltered, s3.Decision?.Outcome);

        // 2. Genuine visual change -> reported; STILL ZERO ComputerSnapshotTool / Worker / LLM calls!
        var s4 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.True(s4!.Sampled);
        Assert.True(s4.ChangeReported);
        Assert.NotNull(s4.ChangeReport);
        Assert.False(s4.ChangeReport!.IssuesControlCredential);
        Assert.False(s4.ChangeReport.RefreshesAuthorization);
        Assert.Equal(0, harness.Worker.ObserveCalls);
        Assert.Equal(0, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);

        // 3. Real action still executes & verifies through ComputerSnapshotTool + ComputerActTool (never dropped)
        var turn = await harness.Hub.SubmitInstructionAsync(sessionId, new RealtimeVoiceTurnSubmission("向下滚动一页"));
        Assert.True(turn.Outcome?.GoalAchieved);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.True(harness.Worker.ObserveCalls >= 2);

        // 4. Cross-window frame -> sampler stops immediately and disposes frame source
        var s5 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.False(s5!.Sampled);
        Assert.True(s5.Stopped);
        Assert.Equal(ReadOnlySamplerState.StoppedOnError, s5.State);
        Assert.Equal(ReadOnlySamplerStopReason.CrossWindowDetected, s5.StopReason);
        Assert.Equal(1, harness.FrameSourceFactory.DisposedCount);

        // Next call makes 0 additional captures
        var callsBefore = harness.FrameSourceFactory.TotalCaptureCalls;
        var s6 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.True(s6!.Stopped);
        Assert.Equal(callsBefore, harness.FrameSourceFactory.TotalCaptureCalls);

        // 5. Outbound channel received readonly_sampler_change & readonly_sampler_stopped
        Assert.True(harness.Hub.TryGetOutboundReader(sessionId, out var reader));
        var eventTypes = new List<string>();
        while (reader!.TryRead(out var env))
            eventTypes.Add(env.Type);
        Assert.Contains("readonly_sampler_change", eventTypes);
        Assert.Contains("readonly_sampler_stopped", eventTypes);

        // 6. Stop signal is never dropped even after sampler stopped on error
        var stopAck = await harness.Hub.StopSessionAsync(sessionId, InterruptReason.GlobalHotkeyStop);
        Assert.NotNull(stopAck);
        Assert.True(stopAck!.DispatchClosed);
    }

    [Fact]
    public async Task SessionHub_ReadOnlySampler_StopsImmediatelyOnUnhandledException_AndDisposesChannel()
    {
        using var harness = new M4SamplerHostHarness(
            enabled: true,
            enableReadOnlySampler: true,
            captureHandler: (_, _) => throw new InvalidOperationException("simulated_wgc_crash"));

        var created = harness.Hub.CreateSession(CreateSessionRequest());
        Assert.True(created.Accepted);
        var sessionId = created.SessionId!;

        var step1 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.NotNull(step1);
        Assert.False(step1!.Sampled);
        Assert.True(step1.Stopped);
        Assert.Equal(ReadOnlySamplerState.StoppedOnError, step1.State);
        Assert.Equal(ReadOnlySamplerStopReason.UnhandledException, step1.StopReason);
        Assert.Equal(1, harness.FrameSourceFactory.TotalCaptureCalls);
        Assert.Equal(1, harness.FrameSourceFactory.DisposedCount);
        Assert.Equal(0, harness.Worker.ObserveCalls);

        var step2 = await harness.Hub.RunReadOnlySamplerStepAsync(sessionId);
        Assert.True(step2!.Stopped);
        Assert.Equal(1, harness.FrameSourceFactory.TotalCaptureCalls);
    }

    [Fact]
    public async Task OfflineCombo_SingleSwitch_UsesOneFrameSourceAndRulesOnly()
    {
        var options = new RealtimeDesktopAgentOptions { EnableOfflineComboExperiment = true, EnableLocalModelExperiment = true };
        Assert.True(options.CreateChangeDetectionOptions().Enabled);
        Assert.True(options.CreateReadOnlySamplerOptions().Enabled);
        Assert.False(options.CreateLocalIntentModelOptions().Enabled);
        using var harness = new M4SamplerHostHarness(enabled: true, enableReadOnlySampler: false, offlineCombo: true,
            captureHandler: (r, _) => Task.FromResult(ReadOnlySampleCaptureResult.Ok(
                new ThumbnailFrame(r.SequenceId, r.BoundWindow, TimeSpan.Zero, ThumbW, ThumbH,
                    MakeUniform((byte)(r.SequenceId == 1 ? 225 : 40))))));
        var request = CreateSessionRequest();
        var created = harness.Hub.CreateSession(request with
        {
            Grant = request.Grant with { Capabilities = RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText }
        });
        Assert.True(created.Accepted);
        var id = created.SessionId!;
        Assert.Contains("仅在本机处理", created.Disclosure!.Summary);
        Assert.False(await harness.Hub.StartPttSpeechAsync(id));
        Assert.False(harness.Hub.TrySendPttAudioFrame(id, new byte[4]));
        Assert.Equal(1, harness.FrameSourceFactory.CreateCount);
        Assert.False((await harness.Hub.RunReadOnlySamplerStepAsync(id))!.ChangeReported);
        Assert.True((await harness.Hub.RunReadOnlySamplerStepAsync(id))!.ChangeReported);
        Assert.Equal(2, harness.FrameSourceFactory.TotalCaptureCalls);
        Assert.Equal(0, harness.Worker.ObserveCalls);
        var done = await harness.Hub.SubmitInstructionAsync(id, new RealtimeVoiceTurnSubmission("向下滚动一页"));
        Assert.True(done.Outcome!.GoalAchieved, done.Message);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.Equal(2, harness.Worker.ObserveCalls);
        Assert.Equal(0, done.Outcome.Usage.ModelRequests);
        Assert.Equal(0, done.Outcome.Usage.OutboundImages);
        Assert.Equal(0, harness.HttpHandler.CallCount);
        await harness.Hub.StopSessionAsync(id, InterruptReason.UserStop);
        Assert.True((await harness.Hub.RunReadOnlySamplerStepAsync(id))!.Stopped);
        Assert.Equal(2, harness.FrameSourceFactory.TotalCaptureCalls);
        Assert.Equal(1, harness.FrameSourceFactory.DisposedCount);
    }

    private static WindowIdentity DefaultWindow() =>
        new(Handle: 55, Pid: 12, StartedUtc: new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero), ThreadId: 4);

    private static CreateRealtimeDesktopSessionRequest CreateSessionRequest()
    {
        var now = DateTimeOffset.UtcNow;
        return new CreateRealtimeDesktopSessionRequest
        {
            Binding = new SessionBinding("default", "chat-m4-2", "agent-m4-2", "run-m4-2", DefaultWindow()),
            UserId = "user-m4-2",
            Grant = new CapabilityGrant("grant-m4-2", RealtimeCapabilities.FullWithVisionCloud, now, now.AddMinutes(3)),
            PreviewOnly = false,
            AutoSubmitApprovalTicket = true,
        };
    }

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

    private sealed class M4SamplerHostHarness : IDisposable
    {
        private readonly string _dataRoot;
        public M4SyntheticWorker Worker { get; } = new();
        public CapturingHttpHandler HttpHandler { get; } = new();
        public StubReadOnlyFrameSourceFactory FrameSourceFactory { get; }
        public RealtimeDesktopSessionHub Hub { get; }

        public M4SamplerHostHarness(
            bool enabled,
            bool enableReadOnlySampler,
            Func<ReadOnlySampleFrameRequest, CancellationToken, Task<ReadOnlySampleCaptureResult>>? captureHandler = null,
            bool offlineCombo = false)
        {
            _dataRoot = Path.Combine(Path.GetTempPath(), "pudding-m4-2-tests", Guid.NewGuid().ToString("N"));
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
            FrameSourceFactory = new StubReadOnlyFrameSourceFactory(captureHandler);

            var options = new StaticOptionsMonitor(new RealtimeDesktopAgentOptions
            {
                Enabled = enabled,
                DefaultPreviewMode = false,
                EnableChangeDetectionExperiment = false,
                EnableReadOnlySamplerExperiment = enableReadOnlySampler,
                EnableOfflineComboExperiment = offlineCombo,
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
                TimeProvider.System,
                FrameSourceFactory);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true); }
            catch { }
        }
    }

    private sealed class StubReadOnlyFrameSourceFactory(
        Func<ReadOnlySampleFrameRequest, CancellationToken, Task<ReadOnlySampleCaptureResult>>? captureHandler) : IRealtimeReadOnlyFrameSourceFactory
    {
        public int CreateCount { get; private set; }
        public int TotalCaptureCalls { get; private set; }
        public int DisposedCount { get; private set; }

        public IReadOnlyWindowFrameSource Create(
            SessionBinding binding,
            CapabilityGrant grant,
            IRealtimeClock clock,
            ReadOnlySamplerOptions options)
        {
            CreateCount++;
            return new StubSource(this, binding.Window, captureHandler);
        }

        private sealed class StubSource(
            StubReadOnlyFrameSourceFactory owner,
            WindowIdentity win,
            Func<ReadOnlySampleFrameRequest, CancellationToken, Task<ReadOnlySampleCaptureResult>>? handler) : IReadOnlyWindowFrameSource, IAsyncDisposable
        {
            public Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(ReadOnlySampleFrameRequest request, CancellationToken ct)
            {
                owner.TotalCaptureCalls++;
                if (handler is not null)
                    return handler(request, ct);
                return Task.FromResult(ReadOnlySampleCaptureResult.Ok(
                    new ThumbnailFrame(request.SequenceId, win, TimeSpan.Zero, ThumbW, ThumbH, MakeUniform(200)),
                    win));
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposedCount++;
                return ValueTask.CompletedTask;
            }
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
                DecisionReason = "m4-2-test-approved",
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
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_m4_2\",\"status\":\"completed\",\"output\":[]}}\n\n",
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
