using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M4OfflineComboTests
{
    private const string Scroll = "向下滚动一页";
    private static readonly ThumbnailRect Target = new(1, 0, 5, 3);

    [TestMethod]
    public async Task DefaultOff_NoSamplingAndOriginalCloudRouteStillAvailable()
    {
        var f = new Fixture();
        var session = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(), TestFixtures.DefaultGrant(f.Clock),
            f.Clock, f.Window, f.Planner, f.Window, readOnlyFrameSource: f.Source);
        Assert.IsFalse(session.OfflineComboEnabled);
        Assert.IsFalse((await session.RunReadOnlySamplerStepAsync()).Sampled);
        Assert.AreEqual(0, f.Source.Calls);
        await session.ExecuteInstructionAsync("往下翻一页");
        Assert.AreEqual(1, f.Planner.CallCount);
    }

    [TestMethod]
    public async Task OfflineCombo_EvenAfterRegrant_NoSmallModelCloudOrVisualFallback()
    {
        var f = new Fixture();
        var session = f.Create();
        await session.UpdateGrantAsync(TestFixtures.DefaultGrant(f.Clock,
            RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText));
        var disclosure = session.GetDataFlowDisclosure("cloud-model", "cloud-asr");
        Assert.IsFalse(disclosure.Summary.Contains("cloud-", StringComparison.Ordinal));
        Assert.IsTrue(session.IsReadOnlySamplerEnabled && session.IsChangeDetectionEnabled);
        Assert.IsFalse(session.SubmitCandidateFrame(Frame(99, 35)));
        Assert.IsFalse(session.EvaluateObservationTick(Frame(100, 35)).ShouldReobserve);

        foreach (var text in new[] { "往下翻一页", "点一下顶部工具栏里的过滤图标" })
        {
            if (text.StartsWith("点", StringComparison.Ordinal))
            {
                f.Window.Controls.Clear();
                f.Window.IsIncomplete = true;
            }
            var result = await session.ExecuteInstructionAsync(text);
            Assert.AreEqual(RealtimeSessionPhase.Paused, result.Phase);
            Assert.IsFalse(result.GoalAchieved);
            Assert.AreEqual(0, result.Usage.ModelRequests);
            Assert.AreEqual(0L, result.Usage.OutboundImageBytes);
        }
        Assert.AreEqual(0, f.Model.Calls);
        Assert.AreEqual(0, f.Planner.CallCount);
        Assert.AreEqual(0, f.Window.VisualObserveCount);
        Assert.AreEqual(0, f.Window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task OfflineCombo_OnlyCurrentGrantCanRead_ExpiryDuringCaptureDiscardsFrame()
    {
        var f = new Fixture();
        var noImage = f.Create(capabilities: RealtimeCapabilities.LocalControlOnly);
        Assert.IsTrue((await noImage.ExecuteInstructionAsync(Scroll)).GoalAchieved);
        Assert.AreEqual(ReadOnlySamplerStopReason.GrantMissingReadPermission,
            (await noImage.RunReadOnlySamplerStepAsync()).StopReason);
        Assert.AreEqual(0, f.Source.Calls);

        f = new Fixture();
        var noControls = f.Create(capabilities: RealtimeCapabilities.CaptureWindowImage);
        var result = await noControls.ExecuteInstructionAsync(Scroll);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, result.Failure);
        Assert.AreEqual(0, f.Window.ObserveCount);

        f = new Fixture();
        var session = f.Create();
        await session.RunReadOnlySamplerStepAsync();
        f.Source.Next = req =>
        {
            f.Clock.Advance(TimeSpan.FromMinutes(3));
            return ReadOnlySampleCaptureResult.Ok(Frame(req.SequenceId, 35));
        };
        var step = await session.RunReadOnlySamplerStepAsync();
        Assert.AreEqual(ReadOnlySamplerStopReason.GrantExpired, step.StopReason);
        Assert.IsFalse(step.ChangeReported);
        Assert.AreEqual(0, session.ReadOnlySamplerChangeReportCount);
        Assert.IsTrue(session.IsDispatchClosed);
        Assert.IsFalse((await session.RunReadOnlySamplerStepAsync()).Sampled);
        Assert.AreEqual(2, f.Source.Calls);
    }

    [TestMethod]
    public async Task OfflineCombo_ReportWhileAcquiringLease_ReleasesOldLeaseAndRefreshes()
    {
        var f = new Fixture();
        var gate = new DelayedFirstLease(f.Leases);
        var session = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(), TestFixtures.DefaultGrant(f.Clock),
            f.Clock, f.Window, f.Planner, f.Window, writeLock: gate, readOnlyFrameSource: f.Source, offlineCombo: true);
        await session.RunReadOnlySamplerStepAsync();
        var turn = session.ExecuteInstructionAsync(Scroll);
        Assert.AreEqual(1, f.Leases.ActiveLeases);
        f.Source.Next = req => ReadOnlySampleCaptureResult.Ok(Frame(req.SequenceId, 35));
        Assert.IsTrue((await session.RunReadOnlySamplerStepAsync()).ChangeReported);
        gate.Release.SetResult();
        var result = await turn;
        Assert.IsTrue(result.GoalAchieved, result.Message);
        Assert.AreEqual(2, f.Leases.AcquireAttempts);
        Assert.AreEqual(0, f.Leases.ActiveLeases);
        Assert.AreEqual("s2", f.Window.ExecutedProposals.Single().SnapshotId);
        Assert.AreEqual(1, session.ChangeTriggeredProposalCancels);
    }

    private sealed class DelayedFirstLease(FakeWindowWriteLock inner) : IWindowWriteLock
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IWindowWriteLease?> TryAcquireAsync(long windowHandle, string runId, CancellationToken ct)
        {
            var lease = await inner.TryAcquireAsync(windowHandle, runId, ct);
            await Release.Task;
            return lease;
        }
    }

    [TestMethod]
    public async Task OfflineCombo_ChangeDuringApproval_ReobservesAndReapprovesOnce()
    {
        var f = new Fixture();
        RealtimeSessionCoordinator session = null!;
        var approvals = new List<string>();
        session = f.Create(new ScriptedApprovalGate(async (request, ct) =>
        {
            approvals.Add(request.Proposal.SnapshotId);
            if (approvals.Count == 1)
            {
                f.Source.Next = req => ReadOnlySampleCaptureResult.Ok(Frame(req.SequenceId, 35, Target));
                var moved = await session.RunReadOnlySamplerStepAsync(Target, ct);
                Assert.AreEqual(ChangeDetectionOutcome.TargetRegionChanged, moved.Decision?.Outcome);
                Assert.IsFalse(moved.ChangeReport!.IssuesControlCredential);
                Assert.IsFalse(moved.ChangeReport.RefreshesAuthorization);
                Assert.IsFalse((await session.RunReadOnlySamplerStepAsync(Target, ct)).ChangeReported);
                Assert.AreEqual(1, f.Window.ObserveCount);
            }
            return ApprovalOutcome.Approved;
        }));
        await session.RunReadOnlySamplerStepAsync(Target);
        var result = await session.ExecuteInstructionAsync(Scroll);
        Assert.IsTrue(result.GoalAchieved, result.Message);
        Assert.AreEqual(1, session.ChangeTriggeredProposalCancels);
        CollectionAssert.AreEqual(new[] { "s1", "s2" }, approvals);
        Assert.AreEqual("s2", f.Window.ExecutedProposals.Single().SnapshotId);
        Assert.AreEqual(3, f.Window.ObserveCount);
        Assert.HasCount(1, result.CommittedActions);
        Assert.AreEqual(0, f.Leases.ActiveLeases);
        Assert.AreEqual(25, f.Window.Controls.Single().ScrollOffset);
    }

    [TestMethod]
    public async Task OfflineCombo_CrossWindowDuringApproval_EndsWithoutRetryOrDispatch()
    {
        var f = new Fixture();
        f.Source.Next = req => ReadOnlySampleCaptureResult.Ok(Frame(req.SequenceId, 20),
            req.BoundWindow with { Pid = 999 });
        RealtimeSessionCoordinator session = null!;
        session = f.Create(new ScriptedApprovalGate(async (_, ct) =>
        {
            var step = await session.RunReadOnlySamplerStepAsync(ct: ct);
            Assert.AreEqual(ReadOnlySamplerStopReason.CrossWindowDetected, step.StopReason);
            return ApprovalOutcome.Approved;
        }));
        var result = await session.ExecuteInstructionAsync(Scroll);
        Assert.IsFalse(result.GoalAchieved);
        Assert.AreEqual(InterruptReason.WindowReplaced, session.LastInterruptReason);
        Assert.IsFalse(await session.ResumeAfterPauseAsync());
        Assert.IsFalse((await session.ExecuteInstructionAsync(Scroll)).GoalAchieved);
        Assert.AreEqual(1, f.Window.ObserveCount);
        Assert.AreEqual(0, f.Window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task OfflineCombo_ApprovalLeaseAndReadbackCannotBeSkipped()
    {
        var f = new Fixture();
        var rejected = f.Create(new ScriptedApprovalGate((_, _) => Task.FromResult(ApprovalOutcome.Rejected)));
        Assert.IsFalse((await rejected.ExecuteInstructionAsync(Scroll)).GoalAchieved);
        Assert.AreEqual(0, f.Leases.AcquireAttempts);
        f.Leases.AllowAcquire = false;
        Assert.IsFalse((await f.Create().ExecuteInstructionAsync(Scroll)).GoalAchieved);
        Assert.AreEqual(0, f.Window.ExecuteCallCount);
        f.Leases.AllowAcquire = true;
        f.Window.CustomExecutor = (_, p, _) => Task.FromResult(
            new ActionExecutionReceipt(p.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true));
        var unchanged = await f.Create().ExecuteInstructionAsync(Scroll);
        Assert.IsFalse(unchanged.GoalAchieved);
        Assert.AreEqual(FailureClassification.ApplicationUnresponsive, unchanged.Failure);
        Assert.AreEqual(1, f.Window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task OfflineCombo_OneHundredStops_LateApprovalsCannotDispatch()
    {
        for (var i = 0; i < 100; i++)
        {
            var f = new Fixture();
            var pending = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new ScriptedApprovalGate((_, _) => pending.Task);
            var session = f.Create(gate);
            await session.RunReadOnlySamplerStepAsync();
            var turn = session.ExecuteInstructionAsync(Scroll);
            Assert.AreEqual(1, gate.CallCount);
            var ack = await session.InterruptWithAckAsync(i % 2 == 0 ? InterruptReason.UserStop : InterruptReason.UserTakeoverInput);
            Assert.IsTrue(ack.DispatchClosed);
            pending.SetResult(ApprovalOutcome.Approved);
            Assert.IsFalse((await turn).GoalAchieved);
            Assert.IsFalse((await session.RunReadOnlySamplerStepAsync()).Sampled);
            Assert.AreEqual(1, f.Source.Calls);
            Assert.AreEqual(0, f.Window.ExecuteCallCount);
        }
    }

    private static ThumbnailFrame Frame(long sequence, byte intensity, ThumbnailRect? region = null)
    {
        var pixels = new byte[32 * 18];
        Array.Fill(pixels, (byte)220);
        var rect = region ?? new ThumbnailRect(0, 0, 32, 18);
        for (var y = rect.Y; y < rect.Bottom; y++)
            Array.Fill(pixels, intensity, y * 32 + rect.X, rect.Width);
        return new(sequence, TestFixtures.DefaultWindow(), TimeSpan.Zero, 32, 18, pixels);
    }

    private sealed class Fixture
    {
        public VirtualRealtimeClock Clock { get; } = new();
        public SyntheticWindowSimulator Window { get; }
        public ScriptedPlanner Planner { get; } = new();
        public FakeWindowWriteLock Leases { get; } = new();
        public FrameSource Source { get; } = new();
        public ProbeModel Model { get; } = new();

        public Fixture() => Window = new(Clock, TestFixtures.DefaultWindow())
        {
            Controls = [new("list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)]
        };

        public RealtimeSessionCoordinator Create(IActionApprovalGate? approval = null,
            RealtimeCapabilities capabilities = RealtimeCapabilities.FullWithVisionCloud) =>
            new(TestFixtures.DefaultBinding(), TestFixtures.DefaultGrant(Clock, capabilities),
                Clock, Window, Planner, Window, approvalGate: approval, writeLock: Leases,
                readOnlyFrameSource: Source, localIntentOptions: new(true), localIntentModel: Model, offlineCombo: true);
    }

    private sealed class FrameSource : IReadOnlyWindowFrameSource
    {
        public int Calls { get; private set; }
        public Func<ReadOnlySampleFrameRequest, ReadOnlySampleCaptureResult> Next { get; set; } =
            req => ReadOnlySampleCaptureResult.Ok(Frame(req.SequenceId, 220));

        public Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(ReadOnlySampleFrameRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next(request));
        }
    }

    private sealed class ProbeModel : ILocalIntentModel
    {
        public int Calls { get; private set; }

        public Task<LocalIntentPrediction> PredictAsync(string text, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new LocalIntentPrediction(ScrollDirection.Down, 1));
        }
    }
}
