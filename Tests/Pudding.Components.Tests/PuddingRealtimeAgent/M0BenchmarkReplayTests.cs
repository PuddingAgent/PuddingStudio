using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// M0 five-class benchmark replay suite (滚动 / 展开 / 文本更正 / 视觉定位 / 接管)
/// plus the §7 100-iteration repeatable cancellation timing suite.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M0BenchmarkReplayTests
{
    [TestMethod]
    public void M0Catalog_Freezes_All_Five_Task_Categories_With_Pending_Real_Baselines()
    {
        Assert.HasCount(5, M0BenchmarkCatalog.Tasks);
        CollectionAssert.AreEquivalent(
            Enum.GetValues<M0TaskCategory>(),
            M0BenchmarkCatalog.Tasks.Select(t => t.Category).ToArray());

        foreach (var task in M0BenchmarkCatalog.Tasks)
        {
            Assert.AreEqual(M0BenchmarkCatalog.BaselineStatusPendingMeasurement, task.TurnByTurnBaselineStatus,
                $"Task {task.TaskId} has no live measurement yet and must be explicitly marked '待测'.");
        }
    }

    // ==================== Category 1: Scroll ====================

    [TestMethod]
    public async Task Category1_Scroll_SingleScrollableList_ZeroModelCalls_ZeroImages_Verified()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            FirstVisibleItem = "Row-0",
            Controls =
            [
                new ObservedControl("r_list", "日志列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 0, ScrollMax: 100),
            ],
        };
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock, RealtimeCapabilities.LocalControlOnly),
            clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase);
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.IsTrue(outcome.UsedLocalRuleOnly);
        Assert.AreEqual(0, planner.CallCount, "Local short scroll must make 0 planner calls.");
        Assert.AreEqual(0, outcome.Usage.OutboundImages, "Local short scroll must send 0 screenshots.");
        Assert.AreEqual(1, sim.ExecuteCallCount);
        Assert.AreEqual("Row-25", sim.FirstVisibleItem);
        Assert.IsNotNull(outcome.Timeline.EndToEndLatency);
        Assert.IsNotNull(outcome.Timeline.InputToFirstValidActionLatency);
    }

    [TestMethod]
    public async Task Category1_Scroll_AlreadyAtBottom_NotifiesClearlyWithoutDispatch()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            FirstVisibleItem = "Row-100",
            Controls =
            [
                new ObservedControl("r_list", "日志列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 100, ScrollMax: 100),
            ],
        };
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock, RealtimeCapabilities.LocalControlOnly),
            clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase);
        Assert.IsTrue(outcome.GoalAchieved);
        StringAssert.Contains(outcome.Message, "已到底");
        Assert.AreEqual(0, sim.ExecuteCallCount);
        Assert.AreEqual(0, planner.CallCount);
    }

    [TestMethod]
    public async Task Category1_Scroll_MultipleScrollableRegions_PausesAndAsksUser()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls =
            [
                new ObservedControl("r_left", "左侧导航", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100),
                new ObservedControl("r_main", "主内容区", "List", ["scroll_down"], ScrollOffset: 0, ScrollMax: 100),
            ],
        };
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock, RealtimeCapabilities.LocalControlOnly),
            clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.IsFalse(outcome.GoalAchieved);
        Assert.AreEqual(FailureClassification.AmbiguousTarget, outcome.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount);
        Assert.AreEqual(0, planner.CallCount);
    }

    // ==================== Category 2: Expand & Find ====================

    [TestMethod]
    public async Task Category2_ExpandSettingsAndFindDisplay_ExpandsThenLocatesAndStops()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls =
            [
                new ObservedControl("r_settings", "设置", "TreeItem", ["expand", "collapse"], State: "collapsed"),
            ],
        };

        var planner = new ScriptedPlanner((req, ct) =>
        {
            var display = req.Snapshot.Controls.FirstOrDefault(c => c.Name == "显示");
            if (display is not null)
            {
                return ScriptedPlanner.YieldEvents(new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(
                        req.IntentVersion,
                        "a-locate-display",
                        req.Snapshot.SnapshotId,
                        "locate",
                        ElementRef: display.Ref,
                        IsComplete: true)));
            }

            var settings = req.Snapshot.Controls.Single(c => c.Name == "设置");
            return ScriptedPlanner.YieldEvents(new PlannerStreamEvent(
                PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(
                    req.IntentVersion,
                    "a-expand-settings",
                    req.Snapshot.SnapshotId,
                    "expand",
                    ElementRef: settings.Ref,
                    Expected: new GoalExpectation(IntentGoalKind.ExpandAndFind, "设置", "expanded", ExpectedVisibleControlName: "显示", StopAfterLocate: true),
                    IsComplete: true)));
        });

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock),
            clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "展开左边的设置，找一下显示选项",
            explicitGoal: new GoalExpectation(IntentGoalKind.ExpandAndFind, "设置", "expanded", ExpectedVisibleControlName: "显示", StopAfterLocate: true));

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase, outcome.Message);
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.AreEqual(1, sim.ExecuteCallCount, "Should expand settings once and stop after locating Display.");
        Assert.AreEqual("expand", sim.ExecutedProposals[0].Action);
        Assert.AreEqual(0, outcome.Usage.OutboundImages, "Control tree succeeded so no image egress was needed.");
    }

    // ==================== Category 3: Speech Cancel & Failure Draft ====================

    [TestMethod]
    public async Task Category3_SpeechCanceled_DiscardsTranscriptAndExecutesNothing()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var speech = TestFixtures.ToAsyncSpeech(
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 1, Text: "在搜索框输入周报", IsFinal: true),
            new SpeechStreamEvent(SpeechEventKind.Canceled));

        var outcome = await coordinator.RunSpeechTurnAsync(speech);

        Assert.AreEqual(RealtimeSessionPhase.WaitingForInstruction, outcome.Phase);
        Assert.IsNull(outcome.DraftText);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task Category3_SpeechFailed_RetainsConfirmedTextAsDraftOnly_NoAutoExecution()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var speech = TestFixtures.ToAsyncSpeech(
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 1, Text: "在搜索框输入", IsFinal: true),
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 2, Text: "月报未确认", IsFinal: false),
            new SpeechStreamEvent(SpeechEventKind.Failed, ErrorCode: "voice_connection_failed"));

        var outcome = await coordinator.RunSpeechTurnAsync(speech);

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual("在搜索框输入", outcome.DraftText, "Only IsFinal confirmed sentences may be retained as draft.");
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    // ==================== Category 4: Visual Locate ====================

    [TestMethod]
    public async Task Category4_VisualLocate_UsesVisualOnlySnapshotAndVerifiesTargetState()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            IsIncomplete = true,
            Controls = [],
            VisualFrame = new VisualFrame(
                CanPoint: true,
                Width: 1280,
                Height: 720,
                ImageByteCount: 64_000,
                GuideImageByteCount: 48_000,
                Targets:
                [
                    new VisualTarget(1, 120, 35, "过滤"),
                    new VisualTarget(2, 160, 35, "相邻按钮"),
                ]),
        };

        var planner = new ScriptedPlanner((req, ct) =>
        {
            Assert.IsTrue(req.Snapshot.IsVisualOnly);
            Assert.IsTrue(req.CanSendImage);
            return ScriptedPlanner.YieldEvents(new PlannerStreamEvent(
                PlannerStreamEventKind.Proposal,
                Proposal: new ActionProposal(
                    req.IntentVersion,
                    "a-vis-1",
                    req.Snapshot.SnapshotId,
                    "image_click",
                    TargetId: 1,
                    Expected: req.ExpectedGoal,
                    IsComplete: true)));
        });

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "点一下顶部工具栏里的过滤图标",
            explicitGoal: new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "过滤面板", ExpectedState: "open"));

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase, outcome.Message);
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.AreEqual(1, sim.VisualObserveCount);
        Assert.AreEqual(2, outcome.Usage.OutboundImages, "Both original and numbered guide images must count toward image budget.");
        Assert.AreEqual(112_000, outcome.Usage.OutboundImageBytes);
    }

    [TestMethod]
    public async Task Category4_VisualLocate_AdjacentWrongClick_ClassifiedAsModelError_NeverFalseSuccess()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            IsIncomplete = true,
            Controls = [],
            VisualFrame = new VisualFrame(true, 1280, 720, 50_000, 0, [new VisualTarget(1, 120, 35, "过滤"), new VisualTarget(2, 160, 35, "相邻")]),
        };

        var planner = new ScriptedPlanner((req, ct) => ScriptedPlanner.YieldEvents(new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, "a-wrong-adj", req.Snapshot.SnapshotId, "image_click", TargetId: 2, Expected: req.ExpectedGoal, IsComplete: true))));

        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "点一下过滤图标",
            explicitGoal: new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "过滤面板", ExpectedState: "open"));

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.IsFalse(outcome.GoalAchieved);
        Assert.AreEqual(FailureClassification.ModelError, outcome.Failure);
        StringAssert.Contains(outcome.Message, "Adjacent/wrong target");
    }

    [TestMethod]
    public async Task Category4_VisualLocate_RefusedImageEgress_ZeroUnauthorizedUploads()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            IsIncomplete = true,
            Controls = [],
            VisualFrame = new VisualFrame(true, 1280, 720, 50_000, 0, [new VisualTarget(1, 120, 35)]),
        };
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock, RealtimeCapabilities.LocalControlOnly | RealtimeCapabilities.SendTextToCloud),
            clock, sim, planner, sim);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "点一下过滤图标",
            explicitGoal: new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "过滤面板", ExpectedState: "open"));

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, outcome.Failure);
        Assert.AreEqual(0, sim.VisualObserveCount);
        Assert.AreEqual(0, planner.CallCount);
        Assert.AreEqual(0, outcome.Usage.OutboundImages);
    }

    // ==================== Category 5: Takeover & 100 Repeatable Cancellations (§7) ====================

    [TestMethod]
    public async Task Category5_100RepeatableCancellationTimings_ZeroPostStopDispatches_StopLatencyWithin100ms()
    {
        var stopLatenciesMs = new List<double>(100);
        var postStopDispatches = 0;

        // 5 stages x 20 iterations = 100 repeatable cancellation timings (§7):
        // 0: during approval, 1: before planner returns, 2: during observation/queue, 3: after commit, 4: during post-action verify
        for (var i = 0; i < 100; i++)
        {
            var stage = i % 5;
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = new SyntheticWindowSimulator(clock, win)
            {
                Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
            };

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RealtimeSessionCoordinator? coordinator = null;

            IActionApprovalGate? approvalGate = stage == 0
                ? new ScriptedApprovalGate(async (req, ct) =>
                {
                    gateEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return ApprovalOutcome.Approved;
                })
                : null;

            var planner = stage == 1
                ? new ScriptedPlanner((req, ct) => WaitThenEmitAsync(req, gateEntered, ct))
                : new ScriptedPlanner();

            if (stage == 2)
            {
                sim.OnObserve = req =>
                {
                    if (req.Reason == "turn_initial")
                    {
                        // Interrupt right as observation completes (queued before dispatch)
                        coordinator!.InterruptAsync(InterruptReason.UserStop).GetAwaiter().GetResult();
                    }
                };
            }
            else if (stage == 3)
            {
                sim.CustomExecutor = async (snap, proposal, ct) =>
                {
                    gateEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified);
                };
            }
            else if (stage == 4)
            {
                sim.OnObserve = req =>
                {
                    if (req.Reason == "post_action_verify")
                    {
                        coordinator!.InterruptAsync(InterruptReason.UserStop).GetAwaiter().GetResult();
                    }
                };
            }

            coordinator = new RealtimeSessionCoordinator(
                TestFixtures.DefaultBinding(win),
                TestFixtures.DefaultGrant(clock),
                clock,
                sim,
                planner,
                sim,
                approvalGate: approvalGate);

            var instruction = stage == 1 ? "请把月报填入搜索栏中，先别提交" : "在搜索框输入月报，先别提交";
            var turnTask = coordinator.ExecuteInstructionAsync(instruction);

            if (stage is 0 or 1 or 3)
            {
                await gateEntered.Task;
                var executedBeforeStop = sim.ExecuteCallCount;
                await coordinator.InterruptAsync(InterruptReason.UserStop);
                var outcome = await turnTask;

                if (outcome.Timeline.StopToDispatchCloseLatency is { } latency)
                    stopLatenciesMs.Add(latency.TotalMilliseconds);

                if (stage is 0 or 1)
                {
                    Assert.AreEqual(0, sim.ExecuteCallCount, $"Stage {stage} must not dispatch after stop.");
                    postStopDispatches += sim.ExecuteCallCount - executedBeforeStop;
                }
                else if (stage == 3)
                {
                    // Commit happened BEFORE stop -> MUST mark PendingVerification, NEVER "not executed".
                    Assert.AreEqual(RealtimeSessionPhase.PendingVerification, outcome.Phase);
                    Assert.HasCount(1, outcome.PendingVerificationActionIds);
                    postStopDispatches += sim.ExecuteCallCount - executedBeforeStop;
                }
            }
            else
            {
                var outcome = await turnTask;
                if (outcome.Timeline.StopToDispatchCloseLatency is { } latency)
                    stopLatenciesMs.Add(latency.TotalMilliseconds);

                if (stage == 2)
                {
                    Assert.AreEqual(0, sim.ExecuteCallCount, "Stage 2 queued stop must result in 0 dispatches.");
                }
                else
                {
                    Assert.AreEqual(1, sim.ExecuteCallCount, "Stage 4 stop during verify must not dispatch any second action.");
                }
            }

            releaseWork.TrySetResult();
        }

        Assert.AreEqual(0, postStopDispatches, "Post-stop new dispatches must be strictly 0 across all 100 runs.");
        Assert.HasCount(100, stopLatenciesMs);
        stopLatenciesMs.Sort();
        var p95 = stopLatenciesMs[(int)Math.Ceiling(stopLatenciesMs.Count * 0.95) - 1];
        Assert.IsLessThanOrEqualTo(100.0, p95, $"Stop-to-close P95 must be <= 100ms, actual={p95}ms");
    }

    [TestMethod]
    public async Task Category5_ExecutorOwnInput_IsNotMisclassifiedAsUserTakeover_WhileRealUserInputPauses()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win);
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        // Executor-generated input must NOT trigger takeover.
        var interruptedBySelf = await coordinator.NotifyInputActivityAsync(isFromExecutor: true);
        Assert.IsFalse(interruptedBySelf);
        Assert.IsFalse(coordinator.IsDispatchClosed);

        // Real user mouse/keyboard input MUST trigger takeover pause.
        var interruptedByUser = await coordinator.NotifyInputActivityAsync(isFromExecutor: false);
        Assert.IsTrue(interruptedByUser);
        Assert.IsTrue(coordinator.IsDispatchClosed);
        Assert.AreEqual(RealtimeSessionPhase.Paused, coordinator.Phase);
        Assert.AreEqual(InterruptReason.UserTakeoverInput, coordinator.LastInterruptReason);

        // User explicitly clicks "继续" to resume.
        Assert.IsTrue(await coordinator.ResumeAfterPauseAsync());
        Assert.IsFalse(coordinator.IsDispatchClosed);
    }

    [TestMethod]
    public async Task Category5_VoiceStopPhrase_InterruptsImmediatelyDuringIncrementalTranscript()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], Value: "")],
        };
        var coordinator = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim);

        var speech = TestFixtures.ToAsyncSpeech(
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 1, Text: "在搜索框输入月报", IsFinal: false),
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 2, Text: "停一下", IsFinal: false));

        var outcome = await coordinator.RunSpeechTurnAsync(speech);

        Assert.AreEqual(RealtimeSessionPhase.Paused, outcome.Phase);
        Assert.AreEqual(FailureClassification.UserInterrupted, outcome.Failure);
        Assert.AreEqual(0, sim.ExecuteCallCount);
        Assert.IsTrue(coordinator.IsDispatchClosed);
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> WaitThenEmitAsync(
        PlannerRequest req,
        TaskCompletionSource entered,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(req.IntentVersion, "never", req.Snapshot.SnapshotId, "set_value", ElementRef: "r1", Text: "月报"));
    }
}
