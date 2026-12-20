using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// M3 independent component tests (语音改口、全局快捷键停止、三类来源接管、费用提示与上限、PTT 与 DesktopInputGap 交互、§5 数据流向披露).
/// Runs strictly inside the pure BCL leaf test boundary without touching host, network, or real Win32 input.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M3VoiceTakeoverAndCostTests
{
    private static (VirtualRealtimeClock Clock, SyntheticWindowSimulator Window, SessionBinding Binding, CapabilityGrant Grant)
        CreateFixture(RealtimeCapabilities capabilities = RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText)
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            FirstVisibleItem = "Row-0",
            Controls =
            [
                new ObservedControl("r_list", "日志列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 0, ScrollMax: 100),
                new ObservedControl("r1", "搜索框", "Edit", ["set_value", "focus"], State: "ready", Value: ""),
                new ObservedControl("r_settings", "设置", "TreeItem", ["expand"], State: "collapsed"),
            ],
        };
        return (clock, sim, TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock, capabilities));
    }

    [TestMethod]
    public async Task VoiceCorrection_SupersedesOldIntentWithoutWaitingForSlowModel_ZeroStaleDispatches()
    {
        var (clock, sim, binding, grant) = CreateFixture();
        var v1EnteredPlanner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v1NeverFinishesUnlessCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v1Canceled = false;
        var events = new List<RealtimeSessionEvent>();

        var planner = new ScriptedPlanner((req, ct) =>
        {
            if (req.IntentVersion == 1)
                return SlowStalePlanAsync(req, v1EnteredPlanner, v1NeverFinishesUnlessCanceled, () => v1Canceled = true, ct);

            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(
                        req.IntentVersion,
                        "act-corrected-monthly",
                        req.Snapshot.SnapshotId,
                        "set_value",
                        ElementRef: "r1",
                        Text: "月报",
                        Expected: new GoalExpectation(IntentGoalKind.SetText, "搜索框", ExpectedValue: "月报", ForbidSubmit: true, ForbiddenWrittenValue: "周报"),
                        IsComplete: true),
                    IntentVersion: req.IntentVersion,
                    InputTokens: 200,
                    OutputTokens: 30));
        });

        var coordinator = new RealtimeSessionCoordinator(
            binding, grant, clock, sim, planner, sim,
            onEvent: e => events.Add(e));

        // Start v1 (slow model trying to write "周报").
        var v1Task = coordinator.ExecuteInstructionAsync("请帮我把周报填到输入框里");
        await v1EnteredPlanner.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // User corrects mid-flight -> SupersedeWithCorrectionAsync must NOT wait for v1 model to return.
        var correctedOutcome = await coordinator.SupersedeWithCorrectionAsync(
            "请帮我把月报填到输入框里，先别提交",
            explicitGoal: new GoalExpectation(IntentGoalKind.SetText, "搜索框", ExpectedValue: "月报", ForbidSubmit: true, ForbiddenWrittenValue: "周报"),
            speechSeconds: 2.5);

        Assert.IsTrue(v1Canceled, "Old planner CancellationToken must be canceled immediately upon correction.");
        Assert.AreEqual(RealtimeSessionPhase.Completed, correctedOutcome.Phase, correctedOutcome.Message);
        Assert.IsTrue(correctedOutcome.GoalAchieved);
        Assert.AreEqual(1, sim.ExecuteCallCount, "Old intent must produce 0 dispatches; only corrected intent writes once.");
        CollectionAssert.AreEqual(new[] { "月报" }, sim.WrittenValues);
        Assert.DoesNotContain("周报", sim.WrittenValues);
        Assert.IsTrue(events.Any(e => e.Kind == RealtimeSessionEventKind.IntentSuperseded));

        // Even if the slow v1 task finishes after release, v1 MUST have 0 dispatches.
        v1NeverFinishesUnlessCanceled.TrySetResult();
        var v1Outcome = await v1Task;
        Assert.AreEqual(FailureClassification.UserInterrupted, v1Outcome.Failure);
        Assert.AreEqual(1, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task VoiceCorrection_Repeated30Races_ZeroStaleDispatchesAndSub100MsClose()
    {
        for (var i = 0; i < 30; i++)
        {
            var (clock, sim, binding, grant) = CreateFixture();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var planner = new ScriptedPlanner((req, ct) =>
            {
                if (req.IntentVersion == 1)
                    return LateEmitIgnoringCancelAsync(req, entered, release);

                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(
                        PlannerStreamEventKind.Proposal,
                        Proposal: new ActionProposal(req.IntentVersion, $"ok-{i}", req.Snapshot.SnapshotId, "scroll_down", "r_list",
                            Expected: new GoalExpectation(IntentGoalKind.Scroll, "日志列表", ExpectedScrollDirection: ScrollDirection.Down),
                            IsComplete: true),
                        IntentVersion: req.IntentVersion));
            });

            var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, sim, planner, sim);
            var oldTask = coordinator.ExecuteInstructionAsync($"帮我处理第 {i} 轮复杂任务");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var ack = await coordinator.InterruptWithAckAsync(InterruptReason.UserVoiceCorrection);
            Assert.IsTrue(ack.DispatchClosed);
            Assert.IsNotNull(ack.StopToDispatchCloseLatency);
            Assert.IsLessThanOrEqualTo(TimeSpan.FromMilliseconds(100), ack.StopToDispatchCloseLatency.Value);

            release.TrySetResult();
            var oldOutcome = await oldTask;
            Assert.AreEqual(FailureClassification.UserInterrupted, oldOutcome.Failure);
            Assert.AreEqual(0, sim.ExecuteCallCount, $"Race #{i}: stale v1 must dispatch 0 actions.");
        }
    }

    [TestMethod]
    public async Task GlobalHotkeyStop_BeforeCommitProducesZeroDispatches_AfterCommitNeverClaimsUndone()
    {
        // Case A: Global hotkey arrives before commit (during planner wait) -> 0 dispatches, MayAlreadyBeCommitted = false.
        {
            var (clock, sim, binding, grant) = CreateFixture();
            var enteredPlanner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var planner = new ScriptedPlanner((req, ct) => WaitForeverPlannerAsync(enteredPlanner, ct));
            var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, sim, planner, sim);

            var turnTask = coordinator.ExecuteInstructionAsync("帮我查找复杂目标");
            await enteredPlanner.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var ack = await coordinator.InterruptWithAckAsync(InterruptReason.GlobalHotkeyStop);
            Assert.AreEqual(InterruptReason.GlobalHotkeyStop, ack.Reason);
            Assert.IsTrue(ack.DispatchClosed);
            Assert.IsFalse(ack.HadInFlightCommittedAction);
            Assert.IsFalse(ack.MayAlreadyBeCommitted);
            Assert.AreEqual(RealtimeSessionPhase.Paused, ack.Phase);

            var outcome = await turnTask;
            Assert.AreEqual(0, sim.ExecuteCallCount);
            Assert.AreEqual(FailureClassification.UserInterrupted, outcome.Failure);
        }

        // Case B: Commit entered serial gate first; global hotkey arrives while executor is in flight.
        // MUST record PendingVerification, NEVER claim the already-submitted input was undone, and forbid replay.
        {
            var (clock, sim, binding, grant) = CreateFixture();
            var enteredExecutor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sim.CustomExecutor = async (snap, prop, ct) =>
            {
                enteredExecutor.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new ActionExecutionReceipt(prop.ActionId, ActionExecutionCompletion.Verified);
            };

            var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, sim, new ScriptedPlanner(), sim);
            var turnTask = coordinator.ExecuteInstructionAsync("在搜索框输入月报，先别提交");
            await enteredExecutor.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var ack = await coordinator.InterruptWithAckAsync(InterruptReason.GlobalHotkeyStop);
            Assert.AreEqual(InterruptReason.GlobalHotkeyStop, ack.Reason);
            Assert.IsTrue(ack.DispatchClosed);
            Assert.IsTrue(ack.HadInFlightCommittedAction, "Commit happened before hotkey stop.");
            Assert.IsTrue(ack.MayAlreadyBeCommitted);
            Assert.AreEqual(RealtimeSessionPhase.PendingVerification, ack.Phase);
            StringAssert.Contains(ack.Message, "未撤销");
            Assert.IsFalse(ack.Message.Contains("已撤销", StringComparison.Ordinal), "Must NEVER claim an already-submitted input was undone.");

            var outcome = await turnTask;
            Assert.AreEqual(RealtimeSessionPhase.PendingVerification, outcome.Phase);
            Assert.AreEqual(FailureClassification.EffectUncertain, outcome.Failure);
            Assert.HasCount(1, outcome.PendingVerificationActionIds);
            Assert.AreEqual(1, sim.ExecuteCallCount);
            Assert.IsFalse(await coordinator.ResumeAfterPauseAsync(), "PendingVerification must not auto-resume.");
        }
    }

    [TestMethod]
    public async Task TakeoverClassifier_DistinguishesTargetWindow_PuddingSelfWindow_UnrelatedWindow_And_InjectedInput()
    {
        var (clock, sim, binding, grant) = CreateFixture();
        var puddingHandles = new HashSet<long> { 9001, 9002 };
        const int puddingPid = 7777;
        var plannerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPlannerContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var planner = new ScriptedPlanner((req, ct) => ControlledPlannerAsync(req, plannerEntered, allowPlannerContinue, ct));
        var coordinator = new RealtimeSessionCoordinator(
            binding, grant, clock, sim, planner, sim,
            puddingWindowHandles: puddingHandles,
            puddingProcessId: puddingPid);

        var turnTask = coordinator.ExecuteInstructionAsync("请帮我分析当前窗口里的日志条目并定位异常项");
        await plannerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 1. Pudding self-window (clicking preview / confirm / stop panel by handle) -> MUST NOT trigger takeover.
        var selfByHandle = await coordinator.NotifyWindowInputActivityAsync(
            new InputActivityEvent(WindowHandle: 9001, ProcessId: puddingPid));
        Assert.AreEqual(InputActivitySource.PuddingSelfWindow, selfByHandle.Source);
        Assert.IsFalse(selfByHandle.ShouldPause);
        Assert.IsFalse(coordinator.IsDispatchClosed);

        // 2. Pudding self-window (child dialog by PID) -> MUST NOT trigger takeover.
        var selfByPid = await coordinator.NotifyWindowInputActivityAsync(
            new InputActivityEvent(WindowHandle: 9999, ProcessId: puddingPid));
        Assert.AreEqual(InputActivitySource.PuddingSelfWindow, selfByPid.Source);
        Assert.IsFalse(selfByPid.ShouldPause);
        Assert.IsFalse(coordinator.IsDispatchClosed);

        // 3. Unrelated window input (e.g., user alt-tabbed/scrolled a different app) -> MUST NOT pause target session.
        var unrelated = await coordinator.NotifyWindowInputActivityAsync(
            new InputActivityEvent(WindowHandle: 55555, ProcessId: 8888));
        Assert.AreEqual(InputActivitySource.UnrelatedWindow, unrelated.Source);
        Assert.IsFalse(unrelated.ShouldPause);
        Assert.IsFalse(coordinator.IsDispatchClosed);

        // 4. Executor / injected input on target window -> MUST NOT trigger takeover.
        var injected = await coordinator.NotifyWindowInputActivityAsync(
            new InputActivityEvent(WindowHandle: binding.Window.Handle, ProcessId: binding.Window.Pid, IsInjected: true));
        Assert.AreEqual(InputActivitySource.ExecutorInjected, injected.Source);
        Assert.IsFalse(injected.ShouldPause);
        Assert.IsFalse(coordinator.IsDispatchClosed);

        Assert.AreEqual(2, coordinator.IgnoredSelfWindowInputCount);
        Assert.AreEqual(1, coordinator.IgnoredUnrelatedWindowInputCount);
        Assert.AreEqual(1, coordinator.IgnoredExecutorInputCount);

        // 5. Real user input inside the bound target window -> MUST immediately pause and close dispatch.
        var targetTakeover = await coordinator.NotifyWindowInputActivityAsync(
            new InputActivityEvent(WindowHandle: binding.Window.Handle, ProcessId: binding.Window.Pid, IsInjected: false, IsExecutorOriginated: false));
        Assert.AreEqual(InputActivitySource.TargetWindow, targetTakeover.Source);
        Assert.IsTrue(targetTakeover.ShouldPause);
        Assert.IsTrue(coordinator.IsDispatchClosed);
        Assert.AreEqual(InterruptReason.UserTakeoverInput, coordinator.LastInterruptReason);

        allowPlannerContinue.TrySetResult();
        var outcome = await turnTask;
        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.UserInterrupted, outcome.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount, "Target-window takeover during model thinking must produce 0 dispatches.");
        Assert.AreEqual(InputActivitySource.TargetWindow, outcome.LastTakeover?.Source);
    }

    [TestMethod]
    public async Task CostHintAndBudgetCap_TracksRequestsImagesAndEstimatedCost_StopsAndShowsCompletedWorkOnCap()
    {
        var (clock, sim, binding, grant) = CreateFixture();
        var costEvents = new List<CostEstimateSummary>();
        var stepNum = 0;

        // Planner expands "设置" on step 1 (returning token usage that brings cost to 0.0040 USD),
        // then would attempt a step 2 if budget didn't stop it.
        var planner = new ScriptedPlanner((req, ct) =>
        {
            stepNum++;
            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(
                        req.IntentVersion,
                        $"act-cost-{stepNum}",
                        req.Snapshot.SnapshotId,
                        "expand",
                        ElementRef: "r_settings",
                        Expected: new GoalExpectation(IntentGoalKind.ExpandAndFind, "设置", "expanded", ExpectedVisibleControlName: "尚未出现的高级选项"),
                        IsComplete: true),
                    IntentVersion: req.IntentVersion,
                    InputTokens: 2000,
                    OutputTokens: 1000));
        });

        var rates = new CostPricingRates(
            PerModelRequestBase: 0.0010m,
            PerThousandInputTokens: 0.0010m,
            PerThousandOutputTokens: 0.0020m,
            PerOutboundImage: 0.0030m,
            PerSpeechMinute: 0.0060m,
            Currency: "USD");

        // 1 step costs: 2000/1000*0.001 + 1000/1000*0.002 = 0.0040 USD.
        // Set cap = 0.0040 USD -> step 1 completes, step 2 MUST be stopped before calling planner again!
        var budget = new SessionBudget(
            MaxModelRequests: 5,
            MaxOutboundImages: 10,
            MaxStepsPerInstruction: 4,
            MaxEstimatedCost: 0.0040m,
            PricingRates: rates);

        var coordinator = new RealtimeSessionCoordinator(
            binding, grant, clock, sim, planner, sim,
            budget: budget,
            onEvent: e =>
            {
                if (e.Kind == RealtimeSessionEventKind.CostUpdated && e.Cost is not null)
                    costEvents.Add(e.Cost);
            });

        var outcome = await coordinator.ExecuteInstructionAsync(
            "展开左边的设置，找一下尚未出现的高级选项",
            explicitGoal: new GoalExpectation(IntentGoalKind.ExpandAndFind, "设置", "expanded", ExpectedVisibleControlName: "尚未出现的高级选项"),
            speechSeconds: 0);

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.BudgetExceeded, outcome.Failure);
        Assert.AreEqual(1, planner.CallCount, "Cost cap must stop step 2 before issuing a second model request.");
        Assert.HasCount(1, outcome.CommittedActions, "Step 1 completed work must be preserved and shown.");
        Assert.AreEqual("expand", outcome.CommittedActions[0].Action);
        StringAssert.Contains(outcome.Message, "已完成 1 步操作");
        StringAssert.Contains(outcome.Message, "expand(r_settings)");

        Assert.IsNotNull(outcome.CostSummary);
        Assert.AreEqual(1, outcome.CostSummary.ModelRequests);
        Assert.AreEqual(5, outcome.CostSummary.MaxModelRequests);
        Assert.AreEqual(0, outcome.CostSummary.OutboundImages);
        Assert.AreEqual(10, outcome.CostSummary.MaxOutboundImages);
        Assert.AreEqual(2000, outcome.CostSummary.InputTokens);
        Assert.AreEqual(1000, outcome.CostSummary.OutputTokens);
        Assert.AreEqual(0.0040m, outcome.CostSummary.TotalEstimatedCost);
        Assert.IsTrue(outcome.CostSummary.LimitReached);
        Assert.IsTrue(outcome.CostSummary.IsEstimate);
        Assert.AreEqual(1, outcome.CostSummary.CompletedActionCount);
        Assert.IsNotEmpty(costEvents);
    }

    [TestMethod]
    public void PttDesktopInputGapAnalyzer_Quantifies500msIdlePenaltyAndTimeoutAccurately()
    {
        // Immediate native dispatch right after PTT release (0ms drain/overhead) -> full 500ms wait.
        var m0 = PttDesktopInputGapAnalyzer.MeasureNativeInputPenalty(pttReleasedAtMs: 1000, asrDrainMs: 0, preDispatchOverheadMs: 0);
        Assert.AreEqual(500, m0.DesktopInputGapWaitMs);
        Assert.IsFalse(m0.BlockedByContinuousActivity);

        // Fast ASR drain (150ms) + local overhead (50ms) = 200ms -> hits 300ms remaining DesktopInputGap wait.
        var m200 = PttDesktopInputGapAnalyzer.MeasureNativeInputPenalty(pttReleasedAtMs: 1000, asrDrainMs: 150, preDispatchOverheadMs: 50);
        Assert.AreEqual(300, m200.DesktopInputGapWaitMs);
        Assert.IsFalse(m200.BlockedByContinuousActivity);

        // Slower ASR drain (350ms) + worker/planner overhead (200ms) = 550ms >= 500ms -> 0ms extra wait.
        var m550 = PttDesktopInputGapAnalyzer.MeasureNativeInputPenalty(pttReleasedAtMs: 1000, asrDrainMs: 350, preDispatchOverheadMs: 200);
        Assert.AreEqual(0, m550.DesktopInputGapWaitMs);
        Assert.IsFalse(m550.BlockedByContinuousActivity);

        // User keeps moving mouse/keyboard after PTT release for 3500ms -> exceeds 3000ms timeout and blocks.
        var mBlocked = PttDesktopInputGapAnalyzer.MeasureNativeInputPenalty(
            pttReleasedAtMs: 1000, asrDrainMs: 150, preDispatchOverheadMs: 50, subsequentUserActivityUntilMs: 4500);
        Assert.IsTrue(mBlocked.BlockedByContinuousActivity);
        Assert.AreEqual(3000, mBlocked.DesktopInputGapWaitMs);

        // UIA control path does not hit DesktopInputGap.
        var mUia = PttDesktopInputGapAnalyzer.MeasureUiaPath(pttReleasedAtMs: 1000, asrDrainMs: 150, preDispatchOverheadMs: 50);
        Assert.AreEqual(0, mUia.DesktopInputGapWaitMs);
        Assert.IsFalse(mUia.BlockedByContinuousActivity);
    }

    [TestMethod]
    public void DataFlowDisclosure_ExplainsAllFourChannelsAndDegradesCleanlyWhenDenied()
    {
        var clock = new VirtualRealtimeClock();

        var fullGrant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud | RealtimeCapabilities.CloudSpeechToText);
        var fullDisclosure = DataFlowDisclosure.Build(fullGrant, "deepseek/deepseek-flash");
        Assert.HasCount(4, fullDisclosure.Channels);
        Assert.IsTrue(fullDisclosure.Channels.All(c => c.Enabled));
        StringAssert.Contains(fullDisclosure.Summary, "deepseek/deepseek-flash");

        // Deny cloud speech & cloud image -> local control + text fallback remain clearly explained.
        var localOnlyGrant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.LocalControlOnly);
        var localDisclosure = DataFlowDisclosure.Build(localOnlyGrant, "deepseek/deepseek-flash");
        Assert.HasCount(4, localDisclosure.Channels);
        Assert.IsFalse(localDisclosure.Channels.Single(c => c.DataCategory == "麦克风音频").Enabled);
        Assert.IsFalse(localDisclosure.Channels.Single(c => c.DataCategory == "窗口图像").Enabled);
        Assert.IsTrue(localDisclosure.Channels.Single(c => c.DataCategory == "窗口控件内容").Enabled);
        StringAssert.Contains(localDisclosure.Channels.Single(c => c.DataCategory == "麦克风音频").FallbackWhenDenied, "普通聊天语音行为不变");
        StringAssert.Contains(localDisclosure.Channels.Single(c => c.DataCategory == "窗口图像").FallbackWhenDenied, "不回退整屏");
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> SlowStalePlanAsync(
        PlannerRequest req,
        TaskCompletionSource entered,
        TaskCompletionSource neverDone,
        Action onCanceled,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        entered.TrySetResult();
        try
        {
            await neverDone.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            onCanceled();
            throw;
        }

        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, "stale-weekly", req.Snapshot.SnapshotId, "set_value", "r1", "周报"),
            IntentVersion: req.IntentVersion);
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> LateEmitIgnoringCancelAsync(
        PlannerRequest req,
        TaskCompletionSource entered,
        TaskCompletionSource release)
    {
        entered.TrySetResult();
        await release.Task;
        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, $"stale-{req.IntentVersion}", req.Snapshot.SnapshotId, "scroll_down", "r_list"),
            IntentVersion: req.IntentVersion);
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> WaitForeverPlannerAsync(
        TaskCompletionSource entered,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> ControlledPlannerAsync(
        PlannerRequest req,
        TaskCompletionSource entered,
        TaskCompletionSource release,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        entered.TrySetResult();
        await release.Task.WaitAsync(ct);
        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, "act-scroll", req.Snapshot.SnapshotId, "scroll_down", "r_list"),
            IntentVersion: req.IntentVersion);
    }
}
