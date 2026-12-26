using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingAgentRuntimeBridge;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

public sealed partial class ExecutionRunCoordinatorBudgetBindingTests
{
    [TestMethod]
    [DataRow("codex")]
    [DataRow("antigravity")]
    [DataRow("dsh")]
    [DataRow(null)]
    public async Task CliProgress_OnlyAdvancingResultsSlideTheWatchdog(string? driver)
    {
        var clock = new ProgressClock();
        var start = clock.GetUtcNow();
        var registry = new ExecutionProgressRegistry(clock);
        var executor = new ProgressExecutor(clock, registry);
        var reader = new Mock<IExecutionCommandReader>();
        reader.Setup(r => r.GetAsync("cmd", It.IsAny<CancellationToken>())).ReturnsAsync(new ExecutionCommandRecord
        {
            CommandId = "cmd", TraceId = null, WorkspaceId = "ws-1", ConversationId = "conv-1",
            TurnId = "turn-1", AgentInstanceId = "agent-1", UserId = "actor-1", Status = CommandStatus.Running,
            AssistantMessageId = "answer", UserMessageId = "question",
            ExecutionProvider = driver == null ? RuntimeBridgeProviderBinding.BuiltIn : new("cli:" + driver, "1")
        });
        var journal = new Mock<IExecutionJournal>();
        var coordinator = new ExecutionRunCoordinator(new FakeLeaseStore(), journal.Object, executor,
            new FakeProfileResolver(), new FakeSnapshotFactory(), new FakeMessageRepository(), reader.Object,
            new FakeInbox(), new FakeAudioResolver(), new FakeLlmConfigService(),
            NullLogger<ExecutionRunCoordinator>.Instance, progressRegistry: registry);
        var lease = new ExecutionLease("cmd", "worker", "ws-1", "conv-1", "turn-1", "run", 1,
            start.AddMinutes(2)) { TraceId = null, AttemptCount = 1 };
        journal.Setup(j => j.StartRunAsync(lease, It.IsAny<string>(), It.IsAny<NewConversationEvent>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new AppendResult(1, 1, 1));
        journal.Setup(j => j.AppendOutputAsync(lease, It.IsAny<IReadOnlyList<NewConversationEvent>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new AppendResult(2, 2, 1));
        journal.Setup(j => j.CommitTerminalAsync(lease, It.IsAny<TurnTerminal>(),
            It.IsAny<IReadOnlyList<NewConversationEvent>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppendResult(3, 3, 1));
        var result = await coordinator.ExecuteAsync(lease, default);
        Assert.AreEqual(TurnTerminalKind.Completed, result.Terminal.Kind, result.Terminal.ErrorMessage);
        var persisted = journal.Invocations.SelectMany(call => call.Arguments)
            .OfType<IReadOnlyList<NewConversationEvent>>().SelectMany(batch => batch).Select(e => e.Type).ToList();
        Assert.Contains(BridgeEventTypes.ToolCallFinished, persisted);
        Assert.DoesNotContain(BridgeEventTypes.ToolCheckpoint, persisted);
        Assert.IsNull(registry.GetSnapshot("run"));
        var snapshots = executor.Snapshots;
        Assert.HasCount(12, snapshots);
        if (driver == null)
        {
            Assert.IsTrue(snapshots.All(s => s.LivenessSequence == 0), "Built-in runtime reports its own progress.");
            return;
        }

        Assert.AreEqual(0L, snapshots[0].MeaningfulSequence, "A tool start alone cannot reset the timeout.");
        Assert.AreEqual(start.AddMinutes(59), snapshots[1].LastMeaningfulProgressAtUtc);
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Continue, Evaluate(61, snapshots[1]));
        Assert.AreEqual(ExecutionWatchdogDecisionKind.HardTimeout, Evaluate(61, snapshots[1], 61));
        Assert.IsGreaterThan(snapshots[1].LivenessSequence, snapshots[4].LivenessSequence);
        Assert.AreEqual(1L, snapshots[4].MeaningfulSequence, "New call ID, same command and result.");
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Stalled, Evaluate(119, snapshots[4]));
        Assert.AreEqual(2L, snapshots[6].MeaningfulSequence, "Different command, same output.");
        Assert.AreEqual(3L, snapshots[8].MeaningfulSequence, "Changed exit code and output.");
        Assert.AreEqual(4L, snapshots[9].MeaningfulSequence, "Visible answer text.");
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Continue, Evaluate(120, snapshots[9]));
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Stalled, Evaluate(179, snapshots[9]));
        Assert.AreEqual(5L, snapshots[10].MeaningfulSequence, "A real completion after the detail cap.");
        Assert.AreEqual(5L, snapshots[11].MeaningfulSequence, "A repeated checkpoint cannot extend the window.");
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Continue, Evaluate(180, snapshots[11]));
        Assert.AreEqual(ExecutionWatchdogDecisionKind.Stalled, Evaluate(210, snapshots[11]));

        ExecutionWatchdogDecisionKind Evaluate(int minutes, ExecutionProgressSnapshot snapshot, int deadline = 1440)
            => ExecutionWatchdogPolicy.Evaluate(start.AddMinutes(minutes), start.AddMinutes(deadline),
                TimeSpan.FromHours(1), snapshot).Kind;
    }

    private sealed class ProgressClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ProgressExecutor(ProgressClock clock, ExecutionProgressRegistry registry) : ITurnExecutor
    {
        public List<ExecutionProgressSnapshot> Snapshots { get; } = [];

        public async IAsyncEnumerable<TurnExecutionEvent> ExecuteAsync(TurnExecutionContext context,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var start = clock.Now;
            var sequence = 0;
            TurnExecutionEvent Frame(string type, object payload) =>
                new($"evt-{++sequence}", type, 1, JsonSerializer.SerializeToElement(payload), false, null);
            TurnExecutionEvent Request(string toolCallId, string arguments) =>
                Frame(BridgeEventTypes.ToolCallStarted, new { toolCallId, name = "shell", arguments });
            TurnExecutionEvent Finish(string toolCallId, int exitCode = 0, string output = "ok") =>
                Frame(BridgeEventTypes.ToolCallFinished, new { toolCallId, name = "shell", exitCode, output });

            foreach (var (minute, evt) in new[]
            {
                (58, Request("1", "build")), (59, Finish("1")),
                (70, Frame(BridgeEventTypes.ThinkingDelta, new { delta = "connecting" })),
                (80, Request("2", "build")), (81, Finish("2")),
                (82, Request("3", "test")), (83, Finish("3")),
                (91, Request("4", "test")), (92, Finish("4", 1, "failed")),
                (119, Frame(BridgeEventTypes.TextDelta, new { delta = "answer" })),
                (150, Frame(BridgeEventTypes.ToolCheckpoint, new { fingerprint = new string('a', 64) })),
                (179, Frame(BridgeEventTypes.ToolCheckpoint, new { fingerprint = new string('a', 64) }))
            })
            {
                clock.Now = start.AddMinutes(minute);
                yield return evt;
                Snapshots.Add(registry.GetSnapshot(context.RunId)!);
            }
            yield return new("done", BridgeEventTypes.TurnCompleted, 1, JsonSerializer.SerializeToElement(new { }),
                true, TurnTerminalInfo.Success("answer", null));
        }
    }
}
