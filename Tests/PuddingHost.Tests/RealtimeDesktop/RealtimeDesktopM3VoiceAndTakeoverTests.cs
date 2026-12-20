using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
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
public sealed class RealtimeDesktopM3VoiceAndTakeoverTests
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task CompositionRoot_ResolvesM3SessionHub_AndDefaultsToDisabledWithZeroSideEffects()
    {
        var dataRoot = CreateTempDataRoot("m3-di-default-off");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
                "--urls", "http://0.0.0.0:18091",
            ]);

            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], options));

            var hub = app.Services.GetRequiredService<IRealtimeDesktopSessionHub>();
            Assert.IsType<RealtimeDesktopSessionHub>(hub);
            Assert.False(hub.IsEnabled);

            var speechFactory = app.Services.GetRequiredService<IRealtimeDesktopSpeechRecognizerFactory>();
            Assert.IsType<PlatformRealtimeDesktopSpeechRecognizerFactory>(speechFactory);

            var createResult = hub.CreateSession(CreateBaseSessionRequest());
            Assert.True(createResult.FeatureDisabled);
            Assert.False(createResult.Accepted);
            Assert.Null(createResult.SessionId);
            Assert.Null(createResult.ChannelTicket);

            var shellStatus = hub.GetShellTakeoverStatus();
            Assert.False(shellStatus.ShellReporterActive);
            Assert.Contains("全局快捷键", shellStatus.FallbackGuarantee);
            Assert.Contains("待测", shellStatus.RealHardwareVerificationStatus);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            CleanupTempDir(dataRoot);
        }
    }

    [Fact]
    public async Task LiveVoiceSession_ReusesRealtimeAsrSession_DisclosesDataFlows_AndExecutesWeeklyToMonthlyOnce()
    {
        using var harness = new M3SessionHarness(
            enabled: true,
            defaultPreviewMode: false,
            recognizer: new ScriptedStreamingRecognizer(async (audio, ct) =>
            {
                var segments = new List<TranscriptSegment>();
                await foreach (var _ in audio.WithCancellation(ct))
                {
                    segments.Add(new TranscriptSegment(1, "在搜索框输入周报", false));
                    segments.Add(new TranscriptSegment(1, "在搜索框输入周报", true));
                }
                segments.Add(new TranscriptSegment(2, "……改成月报，先别提交", true));
                return segments;
            }));

        var created = harness.Hub.CreateSession(CreateBaseSessionRequest(
            capabilities: RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText));

        Assert.True(created.Accepted);
        Assert.NotNull(created.SessionId);
        Assert.NotNull(created.ChannelTicket);
        Assert.NotNull(created.Disclosure);
        Assert.Equal(4, created.Disclosure!.Channels.Count);
        Assert.Contains(created.Disclosure.Channels, c => c.DataCategory == "麦克风音频" && c.Enabled);
        Assert.Contains(created.Disclosure.Channels, c => c.DataCategory == "转写文本" && c.Enabled);
        Assert.Contains(created.Disclosure.Channels, c => c.DataCategory == "窗口控件内容" && c.Enabled);
        Assert.Contains(created.Disclosure.Channels, c => c.DataCategory == "窗口图像" && c.Enabled);

        // Single-use ticket consumption check.
        Assert.True(harness.Hub.TryConsumeChannelTicket(created.SessionId!, created.ChannelTicket));
        Assert.False(harness.Hub.TryConsumeChannelTicket(created.SessionId!, created.ChannelTicket));

        Assert.True(await harness.Hub.StartPttSpeechAsync(created.SessionId!));
        Assert.True(harness.Hub.TrySendPttAudioFrame(created.SessionId!, new byte[3200]));
        // Mid-speech before finish: MUST have 0 writes even after single-sentence IsFinal.
        await Task.Delay(50);
        Assert.Equal(0, harness.Worker.WriteCalls);

        Assert.True(harness.Hub.FinishPttSpeech(created.SessionId!, pttReleasedAtMs: 1000));

        // Drain outbound channel until turn_outcome arrives.
        Assert.True(harness.Hub.TryGetOutboundReader(created.SessionId!, out var reader));
        var events = await ReadUntilTypeAsync(reader!, "turn_outcome", TimeSpan.FromSeconds(5));

        Assert.Contains(events, e => e.Type == "session_ready");
        Assert.Contains(events, e => e.Type == "ptt_started");
        Assert.Contains(events, e => e.Type == "speech_state");
        Assert.Contains(events, e => e.Type == "turn_outcome");

        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.Equal("月报", harness.Worker.SearchBoxValue);
        Assert.DoesNotContain("周报", harness.Worker.WrittenTexts);
        Assert.False(harness.Worker.Submitted);
        Assert.Equal(0, harness.HttpHandler.CallCount);
    }

    [Fact]
    public async Task M4LocalModel_SessionHub_DefaultOffAndOptInAreIndependentOfObservationExperiments()
    {
        using var harness = new M3SessionHarness(enabled: true, defaultPreviewMode: false);
        var options = harness.Options.CurrentValue;
        Assert.False(options.CreateLocalIntentModelOptions().Enabled);
        var baseline = harness.Hub.CreateSession(CreateBaseSessionRequest());
        options.EnableLocalModelExperiment = true;
        Assert.False(options.EnableReadOnlySamplerExperiment);
        Assert.False(options.EnableChangeDetectionExperiment);
        var command = new RealtimeVoiceTurnSubmission("向下翻一页");
        var denied = await harness.Hub.SubmitInstructionAsync(baseline.SessionId!, command);
        Assert.Equal(FailureClassification.AuthorizationDenied, denied.Outcome!.Failure);
        Assert.Equal(0, denied.Outcome.Usage.ModelRequests);
        Assert.Equal(0, harness.Worker.WriteCalls);

        var enabled = harness.Hub.CreateSession(CreateBaseSessionRequest());
        var executed = await harness.Hub.SubmitInstructionAsync(enabled.SessionId!, command);
        Assert.True(executed.Outcome!.GoalAchieved, executed.Message);
        Assert.Equal(1, executed.Outcome.Usage.LocalModelRequests);
        Assert.Equal(0, executed.Outcome.Usage.CloudModelRequests);
        Assert.Equal(1, harness.Worker.WriteCalls);
        Assert.Equal(0, harness.HttpHandler.CallCount);
    }

    [Fact]
    public async Task VoiceCorrection_CancelsSlowModelAndOldVersion_ZeroStaleDispatches()
    {
        var firstHttpEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHttpCanceled = false;
        var callIndex = 0;

        using var harness = new M3SessionHarness(
            enabled: true,
            defaultPreviewMode: false,
            httpAsyncFactory: async (req, ct) =>
            {
                var idx = Interlocked.Increment(ref callIndex);
                if (idx == 1)
                {
                    firstHttpEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstHttpCanceled = true;
                        throw;
                    }
                }

                const string sse =
                    "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"id\":\"fc_2\",\"call_id\":\"call_corr_2\",\"name\":\"computer_act\",\"arguments\":\"\"}}\n\n" +
                    "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"{\\\"action\\\":\\\"set_value\\\",\\\"element_ref\\\":\\\"edit_search\\\",\\\"text\\\":\\\"月报\\\"}\"}\n\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_2\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"id\":\"fc_2\",\"call_id\":\"call_corr_2\",\"name\":\"computer_act\",\"arguments\":\"{\\\"action\\\":\\\"set_value\\\",\\\"element_ref\\\":\\\"edit_search\\\",\\\"text\\\":\\\"月报\\\"}\"}],\"usage\":{\"input_tokens\":100,\"output_tokens\":20}}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            });

        var created = harness.Hub.CreateSession(CreateBaseSessionRequest(
            capabilities: RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "responses", ["vision"])));
        var sid = created.SessionId!;

        // Start v1 slow LLM turn (not matching local rule -> enters HTTP call).
        var v1Task = harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission("请帮我分析一下界面并填周报"));
        await firstHttpEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Correction arrives mid-flight -> atomically closes v1, cancels HTTP request without waiting, executes v2.
        var v2Result = await harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission(
                Instruction: "在搜索框输入月报，先别提交",
                IsCorrection: true));

        Assert.True(firstHttpCanceled, "Old LLM request must be canceled immediately upon correction.");
        Assert.NotNull(v2Result.Outcome);
        Assert.True(v2Result.Outcome!.GoalAchieved, v2Result.Message);
        Assert.Equal("月报", harness.Worker.SearchBoxValue);
        Assert.DoesNotContain("周报", harness.Worker.WrittenTexts);
        Assert.Equal(1, harness.Worker.WriteCalls);

        var v1Result = await v1Task;
        Assert.NotNull(v1Result.Outcome);
        Assert.Equal(FailureClassification.UserInterrupted, v1Result.Outcome!.Failure);
        Assert.Equal(1, harness.Worker.WriteCalls);
    }

    [Fact]
    public async Task GlobalHotkeyStop_SerializesWithCommit_AndNeverClaimsCommittedActionUndone()
    {
        var enteredWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new M3SessionHarness(enabled: true, defaultPreviewMode: false);
        harness.Worker.OnWriteAsync = async (req, ct) =>
        {
            enteredWorker.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new WorkerReply(ComputerCompletion.Verified);
        };

        var created = harness.Hub.CreateSession(CreateBaseSessionRequest());
        var sid = created.SessionId!;

        var inFlightTurn = harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission("在搜索框输入月报，先别提交"));
        await enteredWorker.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var acks = await harness.Hub.StopAllActiveSessionsAsync(InterruptReason.GlobalHotkeyStop);
        var ack = Assert.Single(acks);
        Assert.Equal(InterruptReason.GlobalHotkeyStop, ack.Reason);
        Assert.True(ack.DispatchClosed);
        Assert.True(ack.HadInFlightCommittedAction);
        Assert.True(ack.MayAlreadyBeCommitted);
        Assert.Equal(RealtimeSessionPhase.PendingVerification, ack.Phase);
        Assert.Contains("未撤销", ack.Message);
        Assert.DoesNotContain("已撤销", ack.Message);

        var turnResult = await inFlightTurn;
        Assert.Equal(RealtimeSessionPhase.PendingVerification, turnResult.Outcome!.Phase);
        Assert.Equal(FailureClassification.EffectUncertain, turnResult.Outcome.Failure);
        Assert.Equal(1, harness.Worker.WriteCalls);
    }

    [Fact]
    public async Task ShellTakeoverReporting_FiltersPuddingSelfWindow_UnrelatedWindow_InjectedInput_AndPausesOnTargetWindow()
    {
        var plannerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new M3SessionHarness(
            enabled: true,
            defaultPreviewMode: false,
            httpAsyncFactory: async (req, ct) =>
            {
                plannerEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

        var created = harness.Hub.CreateSession(CreateBaseSessionRequest(
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "responses", ["vision"]),
            puddingWindowHandles: [9001L, 9002L],
            puddingProcessId: 7777));
        var sid = created.SessionId!;

        var thinkingTurn = harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission("请帮我分析日志界面里的异常项目"));
        await plannerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 1. Pudding self-window -> MUST NOT pause.
        var selfEval = Assert.Single(await harness.Hub.ReportShellInputActivityAsync(
            new InputActivityEvent(WindowHandle: 9001, ProcessId: 7777)));
        Assert.Equal(InputActivitySource.PuddingSelfWindow, selfEval.Source);
        Assert.False(selfEval.ShouldPause);

        // 2. Unrelated window -> MUST NOT pause.
        var unrelatedEval = Assert.Single(await harness.Hub.ReportShellInputActivityAsync(
            new InputActivityEvent(WindowHandle: 88888, ProcessId: 4444)));
        Assert.Equal(InputActivitySource.UnrelatedWindow, unrelatedEval.Source);
        Assert.False(unrelatedEval.ShouldPause);

        // 3. Injected input on target window (handle=55, pid=12) -> MUST NOT pause.
        var injectedEval = Assert.Single(await harness.Hub.ReportShellInputActivityAsync(
            new InputActivityEvent(WindowHandle: 55, ProcessId: 12, IsInjected: true)));
        Assert.Equal(InputActivitySource.ExecutorInjected, injectedEval.Source);
        Assert.False(injectedEval.ShouldPause);

        // Shell status should now reflect active read-only reporting.
        Assert.True(harness.Hub.GetShellTakeoverStatus().ShellReporterActive);

        // 4. Target window real user input -> MUST pause immediately with 0 writes.
        var targetEval = Assert.Single(await harness.Hub.ReportShellInputActivityAsync(
            new InputActivityEvent(WindowHandle: 55, ProcessId: 12, IsInjected: false, IsExecutorOriginated: false)));
        Assert.Equal(InputActivitySource.TargetWindow, targetEval.Source);
        Assert.True(targetEval.ShouldPause);

        var outcome = await thinkingTurn;
        Assert.Equal(RealtimeSessionPhase.Paused, outcome.Outcome!.Phase);
        Assert.Equal(FailureClassification.UserInterrupted, outcome.Outcome.Failure);
        Assert.Equal(0, harness.Worker.WriteCalls);
    }

    [Fact]
    public async Task CostHintAndCap_TracksLlmUsageAndImages_StopsNewRequestsOnCap_AndShowsCompletedPart()
    {
        const string sseExpand =
            "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"id\":\"fc_exp\",\"call_id\":\"call_exp_1\",\"name\":\"computer_act\",\"arguments\":\"\"}}\n\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"{\\\"action\\\":\\\"expand\\\",\\\"element_ref\\\":\\\"tree_settings\\\"}\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_exp\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"id\":\"fc_exp\",\"call_id\":\"call_exp_1\",\"name\":\"computer_act\",\"arguments\":\"{\\\"action\\\":\\\"expand\\\",\\\"element_ref\\\":\\\"tree_settings\\\"}\"}],\"usage\":{\"input_tokens\":4000,\"output_tokens\":2000}}}\n\n";

        // Pricing: 0.0005/1k input + 0.0015/1k output -> 4000*0.0005/1000 + 2000*0.0015/1000 = 0.002 + 0.003 = 0.0050 USD.
        // Set MaxEstimatedCostUsd = 0.0050m so step 1 finishes expand(tree_settings), then step 2 is blocked by cost cap!
        using var harness = new M3SessionHarness(
            enabled: true,
            defaultPreviewMode: false,
            maxEstimatedCostUsd: 0.0050m,
            httpAsyncFactory: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseExpand, Encoding.UTF8, "text/event-stream"),
            }));

        var created = harness.Hub.CreateSession(CreateBaseSessionRequest(
            capabilities: RealtimeCapabilities.FullWithVisionCloud,
            frozenRoute: new LlmRouteSnapshot("deepseek", "deepseek-flash", "responses", ["vision"])));
        var sid = created.SessionId!;

        var result = await harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission(
                Instruction: "展开左边的设置，找一下尚未出现的高级子项",
                ExplicitGoal: new GoalExpectation(
                    IntentGoalKind.ExpandAndFind,
                    TargetControlName: "设置",
                    ExpectedState: "expanded",
                    ExpectedVisibleControlName: "尚未出现的高级子项")));

        Assert.NotNull(result.Outcome);
        Assert.Equal(RealtimeSessionPhase.Paused, result.Outcome!.Phase);
        Assert.Equal(FailureClassification.BudgetExceeded, result.Outcome.Failure);
        Assert.Equal(1, harness.HttpHandler.CallCount);
        Assert.Single(result.Outcome.CommittedActions);
        Assert.Equal("expand", result.Outcome.CommittedActions[0].Action);
        Assert.Contains("已完成 1 步操作", result.Message);

        Assert.NotNull(result.CostSummary);
        Assert.Equal(1, result.CostSummary!.ModelRequests);
        Assert.Equal(4000, result.CostSummary.InputTokens);
        Assert.Equal(2000, result.CostSummary.OutputTokens);
        Assert.Equal(0.0050m, result.CostSummary.TotalEstimatedCost);
        Assert.True(result.CostSummary.LimitReached);
        Assert.Equal(1, result.CostSummary.CompletedActionCount);
    }

    [Fact]
    public async Task PttTurnSubmission_ReportsDesktopInputGapPenaltyForNativePathAndZeroForUiaPath()
    {
        using var harness = new M3SessionHarness(enabled: true, defaultPreviewMode: false);
        var created = harness.Hub.CreateSession(CreateBaseSessionRequest());
        var sid = created.SessionId!;

        var nativeSimulated = await harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission(
                Instruction: "向下滚动一页",
                PttReleasedAtMs: 1000,
                AsrDrainMs: 180,
                PreDispatchOverheadMs: 70,
                UsesNativeImageInput: true));

        Assert.NotNull(nativeSimulated.PttInputGap);
        Assert.Equal(250, nativeSimulated.PttInputGap!.ElapsedSinceReleaseMs);
        Assert.Equal(250, nativeSimulated.PttInputGap.DesktopInputGapWaitMs);
        Assert.False(nativeSimulated.PttInputGap.BlockedByContinuousActivity);

        var uiaTurn = await harness.Hub.SubmitInstructionAsync(
            sid,
            new RealtimeVoiceTurnSubmission(
                Instruction: "向上滚动一页",
                PttReleasedAtMs: 2000,
                AsrDrainMs: 180,
                PreDispatchOverheadMs: 70,
                UsesNativeImageInput: false));

        Assert.NotNull(uiaTurn.PttInputGap);
        Assert.Equal(0, uiaTurn.PttInputGap!.DesktopInputGapWaitMs);
    }

    [Fact]
    public async Task BidirectionalWebSocketAndInternalShellEndpoints_AuthenticateTicketsAndDesktopTokensEndToEnd()
    {
        using var harness = new M3SessionHarness(enabled: true, defaultPreviewMode: false);
        var dataRoot = CreateTempDataRoot("m3-ws-e2e");
        try
        {
            var dataPaths = PuddingDataRootBootstrapper.Bootstrap(dataRoot);
            const string desktopToken = "m3-test-desktop-token-0123456789";
            var sysConfigPath = dataPaths.SystemConfigFile("system.json");
            Directory.CreateDirectory(Path.GetDirectoryName(sysConfigPath)!);
            await File.WriteAllTextAsync(sysConfigPath, JsonSerializer.Serialize(new
            {
                desktop = new { core = new { controlToken = desktopToken } },
            }));

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddControllers().AddApplicationPart(typeof(PuddingHost.Controllers.RealtimeDesktopSessionController).Assembly);
            builder.Services.AddSingleton<IOptionsMonitor<RealtimeDesktopAgentOptions>>(harness.Options);
            builder.Services.AddSingleton<IRealtimeDesktopSessionHub>(harness.Hub);
            builder.Services.AddSingleton(new DesktopControlTokenValidator(dataRoot));

            await using var app = builder.Build();
            app.UseWebSockets();
            app.MapControllers();
            app.MapDesktopChildEndpoints(PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
            ]));

            await app.StartAsync();
            var baseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());

            var created = harness.Hub.CreateSession(CreateBaseSessionRequest(
                puddingWindowHandles: [9001L],
                puddingProcessId: 7777));
            Assert.True(created.Accepted);

            // 1. Bidirectional WebSocket: authenticate with single-use ticket in first frame (never in URL).
            using var ws = new ClientWebSocket();
            var wsUri = new Uri($"ws://{baseUri.Host}:{baseUri.Port}/api/realtime-desktop/sessions/{created.SessionId}/stream");
            await ws.ConnectAsync(wsUri, CancellationToken.None);

            await SendWsJsonAsync(ws, new { type = "auth", ticket = created.ChannelTicket });
            var readyMsg = await ReceiveWsJsonAsync(ws);
            Assert.Equal("session_ready", readyMsg.GetProperty("type").GetString());

            // 2. Forward external ASR delta + completed (reusing /api/voice/asr flow) -> executes once and streams turn_outcome.
            await SendWsJsonAsync(ws, new { type = "speech_delta", sentenceId = 1, text = "向下滚动一页", isFinal = false });
            await SendWsJsonAsync(ws, new { type = "speech_completed", text = "向下滚动一页", pttReleasedAtMs = 1000.0, asrDrainMs = 200.0 });

            var sawOutcome = false;
            for (var i = 0; i < 10 && !sawOutcome; i++)
            {
                var msg = await ReceiveWsJsonAsync(ws);
                if (msg.GetProperty("type").GetString() == "turn_outcome")
                    sawOutcome = true;
            }
            Assert.True(sawOutcome, "Expected turn_outcome pushed over bidirectional WebSocket.");
            Assert.Equal(1, harness.Worker.WriteCalls);

            // 3. Internal Shell endpoints enforce X-Pudding-Desktop-Token.
            using var http = new HttpClient { BaseAddress = baseUri };
            var unauthResp = await http.PostAsync("/internal/desktop/realtime/stop", null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // 4. Shell read-only takeover report: Pudding self window ignored (pausedCount=0), target window pauses (pausedCount=1).
            using var selfReq = new HttpRequestMessage(HttpMethod.Post, "/internal/desktop/realtime/takeover")
            {
                Content = JsonContent.Create(new
                {
                    windowHandle = 9001L,
                    processId = 7777,
                    isInjected = false,
                    isExecutorOriginated = false,
                    puddingWindowHandles = new[] { 9001L },
                    puddingProcessId = 7777,
                }),
            };
            selfReq.Headers.TryAddWithoutValidation("X-Pudding-Desktop-Token", desktopToken);
            var selfResp = await http.SendAsync(selfReq);
            Assert.Equal(HttpStatusCode.OK, selfResp.StatusCode);
            using (var selfDoc = JsonDocument.Parse(await selfResp.Content.ReadAsStringAsync()))
            {
                Assert.Equal(0, selfDoc.RootElement.GetProperty("pausedCount").GetInt32());
            }

            using var stopReq = new HttpRequestMessage(HttpMethod.Post, "/internal/desktop/realtime/stop");
            stopReq.Headers.TryAddWithoutValidation("X-Pudding-Desktop-Token", desktopToken);
            var stopResp = await http.SendAsync(stopReq);
            Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
            using (var stopDoc = JsonDocument.Parse(await stopResp.Content.ReadAsStringAsync()))
            {
                Assert.Equal(1, stopDoc.RootElement.GetProperty("stoppedCount").GetInt32());
            }

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
            await app.StopAsync();
        }
        finally
        {
            CleanupTempDir(dataRoot);
        }
    }

    private static async Task SendWsJsonAsync(ClientWebSocket ws, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonElement> ReceiveWsJsonAsync(ClientWebSocket ws)
    {
        var buffer = new byte[16384];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, cts.Token);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static async Task<List<RealtimeChannelEnvelope>> ReadUntilTypeAsync(
        System.Threading.Channels.ChannelReader<RealtimeChannelEnvelope> reader,
        string targetType,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var list = new List<RealtimeChannelEnvelope>();
        while (await reader.WaitToReadAsync(cts.Token))
        {
            while (reader.TryRead(out var item))
            {
                list.Add(item);
                if (string.Equals(item.Type, targetType, StringComparison.Ordinal))
                    return list;
            }
        }
        return list;
    }

    private static CreateRealtimeDesktopSessionRequest CreateBaseSessionRequest(
        RealtimeCapabilities capabilities = RealtimeCapabilities.LocalControlOnly,
        LlmRouteSnapshot? frozenRoute = null,
        IReadOnlyCollection<long>? puddingWindowHandles = null,
        int? puddingProcessId = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new CreateRealtimeDesktopSessionRequest
        {
            Binding = new SessionBinding(
                WorkspaceId: "ws-realtime-m3",
                SessionId: "sess-realtime-m3",
                AgentInstanceId: "agent-realtime-m3",
                RunId: $"run-{Guid.NewGuid():N}",
                Window: new WindowIdentity(55, 12, DateTimeOffset.FromUnixTimeSeconds(111), 4)),
            UserId = "user-m3",
            Grant = new CapabilityGrant("grant-m3", capabilities, now.AddSeconds(-1), now.AddMinutes(3)),
            PreviewOnly = false,
            FrozenLlmRoute = frozenRoute,
            PuddingWindowHandles = puddingWindowHandles,
            PuddingProcessId = puddingProcessId,
        };
    }

    private static string CreateTempDataRoot(string prefix) =>
        Path.Combine(Path.GetTempPath(), "PuddingAgent", $"{prefix}-{Guid.NewGuid():N}");

    private static void CleanupTempDir(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private sealed class M3SessionHarness : IDisposable
    {
        private readonly string _dataRoot;

        public M3SyntheticWorker Worker { get; } = new();
        public AsyncCapturingHttpHandler HttpHandler { get; }
        public IOptionsMonitor<RealtimeDesktopAgentOptions> Options { get; }
        public RealtimeDesktopSessionHub Hub { get; }

        public M3SessionHarness(
            bool enabled,
            bool defaultPreviewMode,
            decimal? maxEstimatedCostUsd = 0.05m,
            IStreamingSpeechRecognizer? recognizer = null,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? httpAsyncFactory = null)
        {
            _dataRoot = CreateTempDataRoot("m3-hub");
            var dataPaths = PuddingDataRootBootstrapper.Bootstrap(_dataRoot);
            var visionStorage = new VisionArtifactStorageService(dataPaths, NullLogger<VisionArtifactStorageService>.Instance);
            var visualResolver = new VisualArtifactResolverBridge(visionStorage);

            var windowSession = new ComputerWindowSession(Worker, TimeProvider.System);
            var snapshotTool = new ComputerSnapshotTool(windowSession, visionStorage);
            var actTool = new ComputerActTool(windowSession);

            var approvalService = new InMemoryToolApprovalService(new ApproveAllReviewer(), TimeProvider.System);
            HttpHandler = new AsyncCapturingHttpHandler(httpAsyncFactory);
            var gatewayFactory = new DirectResponsesGatewayFactory(HttpHandler, visualResolver);
            var writeLock = new WindowWriteLockRegistry();

            Options = new StaticOptionsMonitor(new RealtimeDesktopAgentOptions
            {
                Enabled = enabled,
                DefaultPreviewMode = defaultPreviewMode,
                MaxEstimatedCostUsd = maxEstimatedCostUsd,
            });

            var speechFactory = new StubSpeechRecognizerFactory(recognizer ?? new ScriptedStreamingRecognizer((_, _) => Task.FromResult(new List<TranscriptSegment>())));

            Hub = new RealtimeDesktopSessionHub(
                Options,
                snapshotTool,
                actTool,
                approvalService,
                gatewayFactory,
                writeLock,
                visionStorage,
                speechFactory,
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

    private sealed class StubSpeechRecognizerFactory(IStreamingSpeechRecognizer recognizer) : IRealtimeDesktopSpeechRecognizerFactory
    {
        public Task<IStreamingSpeechRecognizer> CreateRecognizerAsync(CancellationToken ct = default) =>
            Task.FromResult(recognizer);
    }

    private sealed class ScriptedStreamingRecognizer(
        Func<IAsyncEnumerable<ReadOnlyMemory<byte>>, CancellationToken, Task<List<TranscriptSegment>>> script) : IStreamingSpeechRecognizer
    {
        public async IAsyncEnumerable<TranscriptSegment> RecognizePcmAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
            string? language = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var segments = await script(audio, ct);
            foreach (var seg in segments)
            {
                ct.ThrowIfCancellationRequested();
                yield return seg;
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
                DecisionReason = "m3-test-approved",
                AllowedScope = ToolApprovalScope.Once,
                RequiresHumanAuthorization = false,
                ReviewerModel = "stub",
            });
    }

    private sealed class AsyncCapturingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? factory) : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            if (factory is not null)
                return await factory(request, cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_empty\",\"status\":\"completed\",\"output\":[]}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            };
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

    private sealed class M3SyntheticWorker : IComputerWorker
    {
        public int WriteCalls { get; private set; }
        public int ScrollOffset { get; private set; }
        public string SearchBoxValue { get; private set; } = "";
        public bool SettingsExpanded { get; private set; }
        public bool Submitted { get; private set; }
        public List<string> WrittenTexts { get; } = [];
        public Func<WorkerRequest, CancellationToken, Task<WorkerReply>>? OnWriteAsync { get; set; }

        public async Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
        {
            if (request.Action is null)
            {
                var stamp = new WindowStamp(55, 12, 111, 4, new PhysicalRect(0, 0, 400, 240), 96);
                var firstItem = ScrollOffset == 0 ? "第 1 条记录" : "第 21 条记录";
                ConnectionObservedControl[] controls =
                [
                    new(new ControlRow("list_1", null, "List", "记录列表", null, $"scroll:{ScrollOffset}/100", false, ["scroll_down", "scroll_up"]), "rt-list-1", $"fp-list-{ScrollOffset}"),
                    new(new ControlRow("item_top", "list_1", "ListItem", firstItem, null, "visible", false, ["select"]), "rt-item-top", $"fp-item-{ScrollOffset}"),
                    new(new ControlRow("edit_search", null, "Edit", "搜索框", SearchBoxValue, "enabled", false, ["set_value"]), "rt-edit-search", $"fp-search-{SearchBoxValue}"),
                    new(new ControlRow("tree_settings", null, "TreeItem", "设置", null, SettingsExpanded ? "expanded" : "collapsed", false, ["expand"]), "rt-settings", $"fp-settings-{SettingsExpanded}"),
                ];
                return new WorkerReply(ComputerCompletion.Verified, Window: stamp, Controls: controls, Png: OneByOnePng, Width: 1, Height: 1);
            }

            WriteCalls++;
            if (OnWriteAsync is not null)
                return await OnWriteAsync(request, cancellation);

            switch (request.Action)
            {
                case "scroll_down":
                    ScrollOffset = Math.Min(100, ScrollOffset + 20);
                    return new WorkerReply(ComputerCompletion.Verified);
                case "scroll_up":
                    ScrollOffset = Math.Max(0, ScrollOffset - 20);
                    return new WorkerReply(ComputerCompletion.Verified);
                case "set_value":
                    SearchBoxValue = request.Text ?? "";
                    WrittenTexts.Add(SearchBoxValue);
                    return new WorkerReply(ComputerCompletion.Verified);
                case "expand":
                    SettingsExpanded = true;
                    return new WorkerReply(ComputerCompletion.Verified);
                default:
                    return WorkerReply.Block("unsupported_action");
            }
        }
    }
}
