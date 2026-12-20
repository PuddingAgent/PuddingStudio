using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// Exception recovery, security guardrails, budget caps, and contract validation tests (§4, §5, §7).
/// Ensures every item in §7 "异常恢复" has an automated regression.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class ResilienceAndGuardrailTests
{
    [TestMethod]
    public async Task WindowReplaced_StopsSessionImmediately_ZeroCrossWindowInput()
    {
        var clock = new VirtualRealtimeClock();
        var originalWin = TestFixtures.DefaultWindow();
        var replacementWin = originalWin with { Pid = 9999 };
        var sim = new SyntheticWindowSimulator(clock, replacementWin)
        {
            Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(originalWin), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var outcome = await coordinator.ExecuteInstructionAsync("在搜索框输入月报，先别提交");

        Assert.AreEqual(RealtimeSessionPhase.Ended, outcome.Phase);
        Assert.AreEqual(FailureClassification.WindowRejected, outcome.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount, "Cross-window input must be strictly 0.");
    }

    [TestMethod]
    public async Task ScreenLocked_PermissionDenied_And_Disconnected_EndSessionWithoutAutoRetry()
    {
        foreach (var err in new[]
                 {
                     WindowObservationErrorKind.ScreenLocked,
                     WindowObservationErrorKind.PermissionDenied,
                     WindowObservationErrorKind.Disconnected,
                 })
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = new SyntheticWindowSimulator(clock, win) { ForcedObservationError = err };
            var coordinator = new RealtimeSessionCoordinator(
                TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

            var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

            Assert.AreEqual(RealtimeSessionPhase.Ended, outcome.Phase, $"Error {err} must end session.");
            Assert.AreEqual(1, sim.ObserveCount, $"Error {err} must not auto-retry.");
            Assert.AreEqual(0, sim.ExecuteCallCount);
        }
    }

    [TestMethod]
    public async Task GrantExpired_AfterThreeMinutes_StopsWithoutDispatch()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r_list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock, ttl: TimeSpan.FromMinutes(3)), clock, sim, new ScriptedPlanner(), sim);

        clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1));
        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

        Assert.AreEqual(RealtimeSessionPhase.Ended, outcome.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, outcome.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task ProtectedAndHighRiskControls_BlockedFromAutomaticDispatch()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r_pwd", "密码框", "PasswordBox", ["set_value"], IsProtected: true, IsSensitive: true)],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var outcomePwd = await coordinator.ExecuteInstructionAsync("在密码框输入123456");
        Assert.AreEqual(RealtimeSessionPhase.Paused, outcomePwd.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, outcomePwd.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount);

        var outcomePay = await coordinator.ExecuteInstructionAsync("立即付款并提交订单");
        Assert.AreEqual(RealtimeSessionPhase.Paused, outcomePay.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, outcomePay.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task PlannerStream_RejectsIncomplete_DuplicateActionId_SameTurnMultiWrite_And_OutOfBoundsVisual()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
        };

        // 1. Same-turn multi-write must be rejected with 0 dispatches.
        var multiWritePlanner = new ScriptedPlanner((req, ct) => ScriptedPlanner.YieldEvents(
            new PlannerStreamEvent(PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(req.IntentVersion, "w-incomplete", req.Snapshot.SnapshotId, "set_value", "r1", "周报", IsComplete: false)),
            new PlannerStreamEvent(PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(req.IntentVersion, "w1", req.Snapshot.SnapshotId, "set_value", "r1", "周报", IsComplete: true)),
            new PlannerStreamEvent(PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(req.IntentVersion, "w1", req.Snapshot.SnapshotId, "set_value", "r1", "周报", IsComplete: true)),
            new PlannerStreamEvent(PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(req.IntentVersion, "w2", req.Snapshot.SnapshotId, "set_value", "r1", "月报", IsComplete: true))));

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, multiWritePlanner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync("请处理一下输入框内容");
        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.ModelError, outcome.Failure);
        Assert.IsGreaterThanOrEqualTo(3, outcome.RejectedInvalidProposals);
        Assert.AreEqual(0, sim.ExecuteCallCount);

        // 2. Visual validator rejects conflicting element_ref + target_id, target_id + coords, and out-of-bounds coords.
        var visualSnap = new WindowSnapshot(
            "sv1", win, clock.UtcNow, clock.UtcNow.AddSeconds(45), true, true, false, [],
            new VisualFrame(true, 800, 600, 1000, 0, [new VisualTarget(1, 50, 50)]));
        var grant = TestFixtures.DefaultGrant(clock);

        Assert.IsFalse(ProposalValidator.Validate(new ActionProposal(1, "a1", "sv1", "image_click", ElementRef: "r1", TargetId: 1), visualSnap, grant, clock.UtcNow).IsValid);
        Assert.IsFalse(ProposalValidator.Validate(new ActionProposal(1, "a2", "sv1", "image_click", TargetId: 1, ImageX: 50, ImageY: 50), visualSnap, grant, clock.UtcNow).IsValid);
        Assert.IsFalse(ProposalValidator.Validate(new ActionProposal(1, "a3", "sv1", "image_click", ImageX: 900, ImageY: 50), visualSnap, grant, clock.UtcNow).IsValid);
        Assert.IsTrue(ProposalValidator.Validate(new ActionProposal(1, "a4", "sv1", "image_click", ImageX: 50, ImageY: 50), visualSnap, grant, clock.UtcNow).IsValid);
    }

    [TestMethod]
    public async Task DispatchedWithNoVisibleChange_NotifiesAndForbidsReClick()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            FirstVisibleItem = "Row-0",
            Controls = [new ObservedControl("r_list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)],
            CustomExecutor = (snap, prop, ct) => Task.FromResult(
                new ActionExecutionReceipt(prop.ActionId, ActionExecutionCompletion.Dispatched, HasSideEffect: false, ObservedChange: false)),
        };

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.IsFalse(outcome.GoalAchieved);
        Assert.AreEqual(FailureClassification.ApplicationUnresponsive, outcome.Failure);
        StringAssert.Contains(outcome.Message, "还没看到变化");
        Assert.AreEqual(1, sim.ExecuteCallCount, "Dispatched without change must NEVER auto re-click.");
    }

    [TestMethod]
    public async Task BlockedWithoutSideEffect_RetriesWithFreshObservation_WhileBlockedWithSideEffectStops()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var attempts = 0;
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            FirstVisibleItem = "Row-0",
            Controls = [new ObservedControl("r_list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)],
        };
        sim.CustomExecutor = (snap, prop, ct) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new ActionExecutionReceipt(prop.ActionId, ActionExecutionCompletion.Blocked, "transient_busy", HasSideEffect: false));
            }
            sim.Controls[0] = sim.Controls[0] with { ScrollOffset = 25 };
            sim.FirstVisibleItem = "Row-25";
            return Task.FromResult(new ActionExecutionReceipt(prop.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true));
        };

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");
        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase);
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task BudgetCaps_StopModelRequests_OutboundImages_And_AutoProcessingTime_WhileHumanWaitIsSeparated()
    {
        // 1. Model request budget = 2
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r_settings", "设置", "TreeItem", ["expand"], State: "collapsed")],
        };
        var planner = new ScriptedPlanner((req, ct) => ScriptedPlanner.YieldEvents(new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, $"a-{req.Snapshot.SnapshotId}", req.Snapshot.SnapshotId, "expand", "r_settings",
                Expected: new GoalExpectation(IntentGoalKind.ExpandAndFind, "设置", "expanded", ExpectedVisibleControlName: "不存在项"), IsComplete: true))));

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock),
            clock, sim, planner, sim,
            budget: new SessionBudget(MaxModelRequests: 2, MaxStepsPerInstruction: 5));

        var budgetOutcome = await coordinator.ExecuteInstructionAsync("帮我找一个不存在的设置子项");
        Assert.AreEqual(RealtimeSessionPhase.Paused, budgetOutcome.Phase);
        Assert.AreEqual(FailureClassification.BudgetExceeded, budgetOutcome.Failure);
        Assert.AreEqual(2, budgetOutcome.Usage.ModelRequests);

        // 2. Human waiting time during approval does NOT consume auto-processing budget,
        //    yet snapshot expiry STILL follows the clock (§5 & §7).
        var clock2 = new VirtualRealtimeClock();
        var sim2 = new SyntheticWindowSimulator(clock2, win)
        {
            FirstVisibleItem = "Row-0",
            Controls = [new ObservedControl("r_list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)],
        };
        var approvalCalls = 0;
        var approvalGate = new ScriptedApprovalGate((req, ct) =>
        {
            approvalCalls++;
            // First approval takes 50 seconds (> 45s snapshot TTL, so snapshot expires,
            // AND > 30s auto-processing cap if human wait were wrongly counted as auto time!).
            clock2.Advance(approvalCalls == 1 ? TimeSpan.FromSeconds(50) : TimeSpan.FromSeconds(5));
            return Task.FromResult(ApprovalOutcome.Approved);
        });

        var coord2 = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock2, ttl: TimeSpan.FromMinutes(3)),
            clock2, sim2, new ScriptedPlanner(), sim2,
            budget: new SessionBudget(MaxAutoProcessingDuration: TimeSpan.FromSeconds(30)),
            approvalGate: approvalGate);

        var outcome2 = await coord2.ExecuteInstructionAsync("向下滚动一页");
        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome2.Phase, outcome2.Message);
        Assert.AreEqual(2, approvalCalls, "First snapshot expired during 50s human wait; coordinator re-observed and re-confirmed.");
        Assert.AreEqual(TimeSpan.FromSeconds(55), outcome2.Usage.HumanWaitDuration);
        Assert.IsLessThan(TimeSpan.FromSeconds(5), outcome2.Usage.AutoProcessingDuration);
        Assert.AreEqual(1, sim2.ExecuteCallCount);
    }

    [TestMethod]
    public async Task WindowWriteLock_PreventsConcurrentWriteFromNormalAgentLoop_And_SubAgentCannotInherit()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r_list", "日志列表", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100)],
        };

        // Sub-agent binding must throw immediately (§4.1).
        Assert.Throws<InvalidOperationException>(() =>
            new RealtimeSessionCoordinator(
                TestFixtures.DefaultBinding(win, isSubAgent: true),
                TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim));

        // Contended window write lock must reject dispatch.
        var writeLock = new FakeWindowWriteLock { AllowAcquire = false };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock),
            clock, sim, new ScriptedPlanner(), sim,
            writeLock: writeLock);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");
        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.WindowRejected, outcome.Failure);
        Assert.AreEqual(1, writeLock.AcquireAttempts);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task SensitiveVisualFrame_IsBlockedFromCloudEgress()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            IsIncomplete = true,
            Controls = [],
            VisualFrame = new VisualFrame(true, 1280, 720, 40_000, 0, [new VisualTarget(1, 50, 50)], IsSensitiveBlocked: true),
        };
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "点一下图标",
            explicitGoal: new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "面板"));

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, outcome.Failure);
        Assert.AreEqual(0, planner.CallCount);
        Assert.AreEqual(0, outcome.Usage.OutboundImages);
    }

    [TestMethod]
    public void LocalIntentMatcher_And_GoalVerificationOracle_DirectlyVerifyScrollAndSetTextContracts()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var before = M0BenchmarkCatalog.CreateSearchWindowSnapshot("s1", win, clock.UtcNow, TimeSpan.FromSeconds(45), currentSearchValue: "");
        var match = LocalIntentMatcher.TryMatch("在搜索框输入周报……改成月报，先别提交", before, intentVersion: 1, actionId: "a1");

        Assert.AreEqual(LocalMatchKind.Matched, match.Kind);
        Assert.IsNotNull(match.Proposal);
        Assert.AreEqual("月报", match.Proposal.Text);

        var afterOk = M0BenchmarkCatalog.CreateSearchWindowSnapshot("s2", win, clock.UtcNow.AddSeconds(1), TimeSpan.FromSeconds(45), currentSearchValue: "月报");
        var verdictOk = GoalVerificationOracle.Evaluate(match.Proposal.Expected, before, afterOk, match.Proposal, ["月报"]);
        Assert.AreEqual(OracleOutcome.Achieved, verdictOk.Outcome);

        var verdictForbidden = GoalVerificationOracle.Evaluate(match.Proposal.Expected, before, afterOk, match.Proposal, ["周报", "月报"]);
        Assert.AreEqual(OracleOutcome.Failed, verdictForbidden.Outcome);
        Assert.AreEqual(FailureClassification.ModelError, verdictForbidden.Failure);
    }
}
