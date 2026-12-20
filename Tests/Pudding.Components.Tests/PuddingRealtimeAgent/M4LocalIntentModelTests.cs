using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M4LocalIntentModelTests
{
    private const string Command = "向下翻一页";
    private readonly VirtualRealtimeClock _clock = new();
    private readonly SyntheticWindowSimulator _window;
    private readonly ScriptedPlanner _cloud = new();
    private readonly FakeWindowWriteLock _lease = new();

    public M4LocalIntentModelTests()
    {
        _window = new(_clock, TestFixtures.DefaultWindow())
        {
            Controls = [new("r1", "日志列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 50, ScrollMax: 100)]
        };
    }

    private RealtimeSessionCoordinator Session(
        ILocalIntentModel? model = null, LocalIntentModelOptions? options = null,
        RealtimeCapabilities grant = RealtimeCapabilities.LocalControlOnly,
        IActionApprovalGate? approval = null, SessionBudget? budget = null) =>
        new(TestFixtures.DefaultBinding(), TestFixtures.DefaultGrant(_clock, grant), _clock,
            _window, _cloud, _window, budget, approval, _lease,
            localIntentOptions: options ?? new(Enabled: true), localIntentModel: model);

    [TestMethod]
    public async Task DefaultOff_DoesNotCallEvenInjectedModel()
    {
        var probe = new Probe(_ => throw new InvalidOperationException());
        var options = new LocalIntentModelOptions();
        Assert.IsFalse(options.Enabled);
        var result = await Session(probe, options, RealtimeCapabilities.FullWithVisionCloud)
            .ExecuteInstructionAsync(Command);
        Assert.AreEqual(0, probe.Calls);
        Assert.AreEqual(1, _cloud.CallCount);
        Assert.AreEqual(0, result.Usage.LocalModelRequests);
        Assert.AreEqual(0, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task OptIn_RulesStayFirst_CompoundNegatedRiskAndStopNeverReachClassifier()
    {
        var probe = new Probe(_ => throw new InvalidOperationException());
        var session = Session(probe);
        Assert.IsFalse(session.IsChangeDetectionEnabled);
        Assert.IsFalse(session.IsReadOnlySamplerEnabled);
        var rule = await session.ExecuteInstructionAsync("向下滚动一页");
        Assert.IsTrue(rule.GoalAchieved);
        Assert.IsTrue(rule.UsedLocalRuleOnly);
        foreach (var instruction in new[] { "不要向下翻一页", "先向下翻一页再删除", "向下翻一页然后向上翻一页",
            "向上还是向下", "提交订单", "在密码框输入密码", "点工具栏", "停一下" })
        {
            var result = await session.ExecuteInstructionAsync(instruction);
            Assert.IsFalse(result.GoalAchieved, instruction);
        }
        Assert.AreEqual(0, probe.Calls);
        Assert.AreEqual(0, _cloud.CallCount);
        Assert.AreEqual(1, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task HighScore_UsesApprovalLeaseAndReadback_LocalCountsAgainstCapButCostsNoCloudFee()
    {
        var gate = new ScriptedApprovalGate((_, _) => Task.FromResult(ApprovalOutcome.Approved));
        var session = Session(approval: gate);
        var result = await session.ExecuteInstructionAsync(Command);
        Assert.IsTrue(result.GoalAchieved, result.Message);
        Assert.IsFalse(result.UsedLocalRuleOnly);
        Assert.AreEqual(1, result.Usage.ModelRequests);
        Assert.AreEqual(1, result.Usage.LocalModelRequests);
        Assert.AreEqual(0, result.Usage.CloudModelRequests);
        Assert.AreEqual(0, result.Usage.OutboundImages);
        Assert.AreEqual(0m, result.Usage.EstimatedCost);
        Assert.AreEqual(0m, session.GetSessionCostSummary().EstimatedModelCost);
        Assert.AreEqual(1, session.GetSessionCostSummary().LocalModelRequests);
        Assert.AreEqual(0, _cloud.CallCount);
        Assert.AreEqual(1, gate.CallCount);
        Assert.AreEqual(1, _lease.AcquireAttempts);
        Assert.AreEqual(2, _window.ObserveCount);
        var proposal = _window.ExecutedProposals.Single();
        Assert.AreEqual("local_model", proposal.Source);
        Assert.AreEqual("scroll_down", proposal.Action);
        Assert.AreEqual("r1", proposal.ElementRef);
        Assert.AreEqual("s1", proposal.SnapshotId);
        Assert.AreEqual(result.IntentVersion, proposal.IntentVersion);
    }

    [TestMethod]
    public async Task WrongDirectionMissingTargetAndAmbiguity_NeverDispatch()
    {
        var wrong = await Session(new Probe(_ => Prediction(ScrollDirection.Up))).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AmbiguousTarget, wrong.Failure);
        var conflict = await Session().ExecuteInstructionAsync(Command, new(IntentGoalKind.Scroll, "其他列表"));
        Assert.AreEqual(FailureClassification.AmbiguousTarget, conflict.Failure);
        var first = _window.Controls.Single();
        _window.Controls.Add(first with { Ref = "r2" });
        var many = await Session().ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AmbiguousTarget, many.Failure);
        _window.Controls = [first with { IsProtected = true }];
        Assert.AreEqual(FailureClassification.AuthorizationDenied, (await Session().ExecuteInstructionAsync(Command)).Failure);
        _window.Controls = [first with { IsSensitive = true }];
        Assert.AreEqual(FailureClassification.AuthorizationDenied, (await Session().ExecuteInstructionAsync(Command)).Failure);
        Assert.AreEqual(0, _window.ExecuteCallCount);
        Assert.AreEqual(0, _cloud.CallCount);
    }

    [TestMethod]
    public async Task ReadOnlyCrossWindowAndExpiredGrants_NoLocalDispatchOrEgress()
    {
        var probe = new Probe(_ => Prediction());
        var readOnly = await Session(probe, grant: RealtimeCapabilities.ReadControls).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, readOnly.Failure);
        _window.ActiveWindow = _window.ActiveWindow with { Handle = 921 };
        var replaced = await Session(probe).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.WindowRejected, replaced.Failure);
        Assert.AreEqual(0, probe.Calls);
        _window.ActiveWindow = TestFixtures.DefaultWindow();
        var expired = await Session(new Probe(_ =>
        {
            _clock.Advance(TimeSpan.FromMinutes(4));
            return Prediction();
        })).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, expired.Failure);
        Assert.AreEqual(0, _window.ExecuteCallCount);
        Assert.AreEqual(0, _cloud.CallCount);
    }

    [TestMethod]
    public async Task InvalidScoreOrUnsafeTarget_CannotEscalateToAuthorizedCloud()
    {
        foreach (var score in new[] { double.NaN, -1, 1.01, double.PositiveInfinity })
        {
            var invalid = new Probe(_ => Prediction(score: score));
            var result = await Session(invalid, grant: RealtimeCapabilities.FullWithVisionCloud)
                .ExecuteInstructionAsync(Command);
            Assert.AreEqual(FailureClassification.ModelError, result.Failure);
        }
        _window.Controls[0] = _window.Controls[0] with { IsSensitive = true };
        var weak = new Probe(_ => Prediction(score: 0.2));
        var denied = await Session(weak, grant: RealtimeCapabilities.FullWithVisionCloud)
            .ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, denied.Failure);
        Assert.AreEqual(0, _cloud.CallCount);
        Assert.AreEqual(0, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task LowScore_FallbackRequiresCloudGrantAndRemainingRequestBudget()
    {
        var weak = new Probe(_ => Prediction(score: 0.69));
        var denied = await Session(weak).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, denied.Failure);
        Assert.AreEqual(0, _cloud.CallCount);
        var limited = await Session(weak, grant: RealtimeCapabilities.FullWithVisionCloud,
            budget: new(MaxModelRequests: 1)).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.BudgetExceeded, limited.Failure);
        Assert.AreEqual(1, limited.Usage.LocalModelRequests);
        Assert.AreEqual(0, _cloud.CallCount);
        var fallback = await Session(weak, grant: RealtimeCapabilities.FullWithVisionCloud).ExecuteInstructionAsync(Command);
        Assert.AreEqual(1, _cloud.CallCount);
        Assert.AreEqual(Command, _cloud.Requests.Single().Instruction);
        Assert.AreEqual(2, fallback.Usage.ModelRequests);
        Assert.AreEqual(1, fallback.Usage.CloudModelRequests);
        Assert.AreEqual(CostPricingRates.Default.PerModelRequestBase, fallback.Usage.EstimatedCost);
        Assert.AreEqual(0, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task ExpiredDuringInferenceOrApproval_ReobserveAndRevalidateWithoutCloudEscalation()
    {
        var inference = 0;
        var slow = new Probe(_ =>
        {
            if (++inference == 1) _clock.Advance(TimeSpan.FromSeconds(46));
            return Prediction();
        });
        var result = await Session(slow, grant: RealtimeCapabilities.FullWithVisionCloud).ExecuteInstructionAsync(Command);
        Assert.IsTrue(result.GoalAchieved);
        Assert.AreEqual(2, result.Usage.LocalModelRequests);
        Assert.AreEqual(TimeSpan.FromSeconds(46), result.Usage.LocalModelDuration);
        Assert.AreEqual("s2", _window.ExecutedProposals.Single().SnapshotId);

        var gate = new ScriptedApprovalGate((_, _) =>
        {
            _clock.Advance(TimeSpan.FromSeconds(46));
            _window.IsIncomplete = true;
            return Task.FromResult(ApprovalOutcome.Approved);
        });
        var stale = await Session(approval: gate, grant: RealtimeCapabilities.FullWithVisionCloud)
            .ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.WindowRejected, stale.Failure);
        Assert.AreEqual(1, gate.CallCount);
        Assert.AreEqual(1, _window.ExecuteCallCount);
        Assert.AreEqual(0, _cloud.CallCount);
    }

    [TestMethod]
    public async Task FailureOrTimeout_NoApprovalNoSilentEgress()
    {
        var gate = new ScriptedApprovalGate((_, _) => Task.FromResult(ApprovalOutcome.Approved));
        foreach (var ms in new[] { -1, 61_000 })
        {
            var model = new Probe(_ =>
            {
                if (ms < 0) throw new InvalidOperationException("untrusted payload");
                _clock.Advance(TimeSpan.FromMilliseconds(ms));
                return Prediction();
            });
            var result = await Session(model, grant: RealtimeCapabilities.FullWithVisionCloud, approval: gate)
                .ExecuteInstructionAsync(Command);
            Assert.AreEqual(ms > 60_000 ? FailureClassification.BudgetExceeded : FailureClassification.ModelError, result.Failure);
            Assert.IsFalse(result.Message.Contains("untrusted payload", StringComparison.Ordinal));
            Assert.AreEqual(1, model.Calls);
        }
        Assert.AreEqual(0, gate.CallCount);
        Assert.AreEqual(0, _cloud.CallCount);
        Assert.AreEqual(0, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task ApprovalRejectionOrLostWriteLease_NeverDispatch()
    {
        var gate = new ScriptedApprovalGate((_, _) => Task.FromResult(ApprovalOutcome.Rejected));
        var denied = await Session(approval: gate).ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, denied.Failure);
        Assert.AreEqual(1, gate.CallCount);
        Assert.AreEqual(0, _lease.AcquireAttempts);
        _lease.AllowAcquire = false;
        var blocked = await Session().ExecuteInstructionAsync(Command);
        Assert.AreEqual(FailureClassification.WindowRejected, blocked.Failure);
        Assert.AreEqual(1, _lease.AcquireAttempts);
        Assert.AreEqual(0, _window.ExecuteCallCount);
    }

    [TestMethod]
    public async Task LateModelAfterStopOrTakeover_ClosesImmediatelyAndNeverFallsThrough()
    {
        InterruptReason[] reasons = [InterruptReason.UserStop, InterruptReason.UserTakeoverInput,
            InterruptReason.UserVoiceCorrection, InterruptReason.PermissionRevoked];
        for (var i = 0; i < 100; i++)
        {
            var late = new TaskCompletionSource<LocalIntentPrediction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new Probe(_ => late.Task); // Intentionally ignores cancellation.
            var session = Session(model, grant: RealtimeCapabilities.FullWithVisionCloud);
            var turn = session.ExecuteInstructionAsync(Command);
            Assert.AreEqual(1, model.Calls);
            var ack = await session.InterruptWithAckAsync(reasons[i % reasons.Length]);
            Assert.IsTrue(ack.DispatchClosed);
            Assert.IsFalse(late.Task.IsCompleted);
            var result = await turn.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(FailureClassification.UserInterrupted, result.Failure);
            Assert.AreEqual(1, result.Usage.LocalModelRequests);
            late.SetResult(new(ScrollDirection.Down, 1));
        }
        Assert.AreEqual(0, _lease.AcquireAttempts);
        Assert.AreEqual(0, _window.ExecuteCallCount);
        Assert.AreEqual(0, _cloud.CallCount);
    }

    [TestMethod]
    public async Task NoVisibleChangeOrLostReceipt_NoFalseSuccessNoReplay()
    {
        foreach (var completion in new[] { ActionExecutionCompletion.Verified, ActionExecutionCompletion.Unknown })
        {
            _window.CustomExecutor = (_, p, _) => Task.FromResult(new ActionExecutionReceipt(p.ActionId, completion));
            var result = await Session().ExecuteInstructionAsync(Command);
            Assert.IsFalse(result.GoalAchieved);
            Assert.AreEqual(completion == ActionExecutionCompletion.Unknown
                ? FailureClassification.EffectUncertain : FailureClassification.ApplicationUnresponsive, result.Failure);
            Assert.HasCount(1, result.CommittedActions);
        }
        Assert.AreEqual(2, _window.ExecuteCallCount);
    }

    private static Task<LocalIntentPrediction> Prediction(ScrollDirection direction = ScrollDirection.Down, double score = 1)
        => Task.FromResult(new LocalIntentPrediction(direction, score));

    private sealed class Probe(Func<CancellationToken, Task<LocalIntentPrediction>> predict) : ILocalIntentModel
    {
        public int Calls { get; private set; }

        public Task<LocalIntentPrediction> PredictAsync(string text, CancellationToken ct)
        {
            Calls++;
            return predict(ct);
        }
    }
}
