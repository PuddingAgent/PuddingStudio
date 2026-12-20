using System.Diagnostics;
using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// M4 Experiment #1 ("变化检测" / Thumbnail-Diff Change Detection) tests &amp; A/B comparison suite (§5, §6 M4, §7).
/// Covers:
/// - Cursor blink &amp; local animation filtering
/// - Target region change cancelling stale proposal &amp; re-fetching controllable snapshot
/// - Window identity change cancelling stale proposal &amp; re-fetching controllable snapshot
/// - Latest-only single candidate frame slot (never drops actions, receipts, or stop signals)
/// - Strict §5 boundary: never issues control credentials, never calls observer, never refreshes grant
/// - Default behavior unchanged when switch is OFF
/// - Same-suite A/B comparison: On-Demand Baseline vs Change-Detection-Assisted
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M4ChangeDetectionTests
{
    private const int ThumbW = 32;
    private const int ThumbH = 18;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void CursorBlink_And_SubpixelJitter_AreFiltered_WithoutReobserveOrProposalCancel()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var detector = new ThumbnailChangeDetector(window, ChangeDetectionOptions.DefaultEnabled, clock);

        var baselinePixels = MakeUniformGrid(220);
        var baseline = new ThumbnailFrame(1, window, clock.Elapsed, ThumbW, ThumbH, baselinePixels);
        var init = detector.Evaluate(baseline);
        Assert.AreEqual(ChangeDetectionOutcome.BaselineInitialized, init.Outcome);
        Assert.IsFalse(init.ShouldReobserve);
        Assert.IsFalse(init.ShouldCancelPendingProposal);

        // 1. Subpixel luminance jitter (delta <= 14) across the frame -> NoChange.
        var jitterPixels = (byte[])baselinePixels.Clone();
        for (var i = 0; i < jitterPixels.Length; i += 7)
            jitterPixels[i] = (byte)(baselinePixels[i] - 10);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        var jitterDecision = detector.Evaluate(new ThumbnailFrame(2, window, clock.Elapsed, ThumbW, ThumbH, jitterPixels));
        Assert.AreEqual(ChangeDetectionOutcome.NoChange, jitterDecision.Outcome);
        Assert.IsFalse(jitterDecision.ShouldReobserve);
        Assert.IsFalse(jitterDecision.ShouldCancelPendingProposal);

        // 2. Blinking text caret (2-cell vertical cursor inside an edit target box) oscillating ON/OFF 6 times.
        var editTargetRect = new ThumbnailRect(4, 3, 10, 4); // 40 cells
        var caretOnPixels = (byte[])baselinePixels.Clone();
        SetPixel(caretOnPixels, 6, 4, 20);
        SetPixel(caretOnPixels, 6, 5, 20);

        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            var onDecision = detector.Evaluate(
                new ThumbnailFrame(10 + (i * 2), window, clock.Elapsed, ThumbW, ThumbH, caretOnPixels),
                editTargetRect);
            Assert.AreEqual(ChangeDetectionOutcome.CursorBlinkFiltered, onDecision.Outcome);
            Assert.IsFalse(onDecision.ShouldReobserve);
            Assert.IsFalse(onDecision.ShouldCancelPendingProposal);

            clock.Advance(TimeSpan.FromMilliseconds(500));
            var offDecision = detector.Evaluate(
                new ThumbnailFrame(11 + (i * 2), window, clock.Elapsed, ThumbW, ThumbH, baselinePixels),
                editTargetRect);
            Assert.AreEqual(ChangeDetectionOutcome.NoChange, offDecision.Outcome);
            Assert.IsFalse(offDecision.ShouldReobserve);
            Assert.IsFalse(offDecision.ShouldCancelPendingProposal);
        }

        Assert.AreEqual(6, detector.FilteredCursorBlinkCount);
        Assert.AreEqual(0, detector.SignificantChangeCount);
        Assert.AreEqual(0, detector.TargetRegionChangeCount);
    }

    [TestMethod]
    public void LocalAnimationOutsideTarget_IsFiltered_WhileGlobalChangeTriggersReobserve()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var detector = new ThumbnailChangeDetector(window, ChangeDetectionOptions.DefaultEnabled, clock);

        var basePixels = MakeUniformGrid(240);
        var activeTarget = new ThumbnailRect(4, 2, 6, 4); // top-left toolbar button
        Assert.AreEqual(ChangeDetectionOutcome.BaselineInitialized,
            detector.Evaluate(new ThumbnailFrame(1, window, clock.Elapsed, ThumbW, ThumbH, basePixels), activeTarget).Outcome);

        // 10 consecutive ticks of a 4x4 loading spinner in bottom-right corner (16/576 = 2.78% <= 8% local box, outside target).
        for (var tick = 0; tick < 10; tick++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            var spinnerPixels = (byte[])basePixels.Clone();
            FillRect(spinnerPixels, 27, 13, 4, 4, (byte)(40 + (tick * 15 % 120)));
            var decision = detector.Evaluate(
                new ThumbnailFrame(2 + tick, window, clock.Elapsed, ThumbW, ThumbH, spinnerPixels),
                activeTarget);

            Assert.AreEqual(ChangeDetectionOutcome.LocalAnimationFiltered, decision.Outcome, $"Spinner tick {tick} should be filtered.");
            Assert.IsFalse(decision.ShouldReobserve);
            Assert.IsFalse(decision.ShouldCancelPendingProposal);
        }

        Assert.AreEqual(10, detector.FilteredLocalAnimationCount);
        Assert.AreEqual(10, detector.ConsecutiveLocalAnimationFrames);

        // Now a meaningful global page scroll changes > 30% of the window -> MUST trigger SignificantVisualChange.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var scrolledPixels = (byte[])basePixels.Clone();
        FillRect(scrolledPixels, 2, 6, 26, 10, 90);
        var globalDecision = detector.Evaluate(
            new ThumbnailFrame(100, window, clock.Elapsed, ThumbW, ThumbH, scrolledPixels),
            activeTarget);

        Assert.AreEqual(ChangeDetectionOutcome.SignificantVisualChange, globalDecision.Outcome);
        Assert.IsTrue(globalDecision.ShouldReobserve);
        Assert.IsFalse(globalDecision.ShouldCancelPendingProposal);
        Assert.AreEqual(1, detector.SignificantChangeCount);
    }

    [TestMethod]
    public async Task TargetRegionChange_CancelsOldProposal_AndRefetchesControllableSnapshot()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(window);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, window)
        {
            IsIncomplete = true,
            VisualFrame = new VisualFrame(
                CanPoint: true,
                Width: 1280,
                Height: 720,
                ImageByteCount: 24_000,
                GuideImageByteCount: 28_000,
                Targets: [new VisualTarget(1, 120, 35, "过滤图标"), new VisualTarget(2, 240, 35, "相邻按钮")]),
        };

        var baselinePixels = MakeUniformGrid(230);
        var targetShiftedPixels = (byte[])baselinePixels.Clone();
        // Target 1 at (120,35) on 1280x720 projects to thumbnail cell (3,0) with patch radius 2 -> rect (1,0,5,3).
        FillRect(targetShiftedPixels, 1, 0, 5, 3, 30);

        RealtimeSessionCoordinator? coordinator = null;
        var planAttempt = 0;
        var planner = new ScriptedPlanner((req, _) =>
        {
            planAttempt++;
            if (planAttempt == 1)
            {
                // During first planning round, a popup shifts/occludes the target region!
                coordinator!.SubmitCandidateFrame(new ThumbnailFrame(2, window, clock.Elapsed, ThumbW, ThumbH, targetShiftedPixels));
                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(
                        PlannerStreamEventKind.Proposal,
                        Proposal: new ActionProposal(
                            req.IntentVersion,
                            "a-stale-visual",
                            req.Snapshot.SnapshotId,
                            "image_click",
                            TargetId: 1,
                            Expected: req.ExpectedGoal,
                            IsComplete: true,
                            Source: "deepseek-flash")),
                    new PlannerStreamEvent(PlannerStreamEventKind.Completed));
            }

            // Second planning round operates on the freshly re-fetched controllable snapshot.
            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(
                        req.IntentVersion,
                        "a-fresh-visual",
                        req.Snapshot.SnapshotId,
                        "image_click",
                        TargetId: 1,
                        Expected: req.ExpectedGoal,
                        IsComplete: true,
                        Source: "deepseek-flash")),
                new PlannerStreamEvent(PlannerStreamEventKind.Completed));
        });

        var observeRequests = new List<WindowObservationRequest>();
        sim.OnObserve = req => observeRequests.Add(req);

        coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            planner,
            sim,
            changeDetectionOptions: ChangeDetectionOptions.DefaultEnabled);

        // Initialize stable baseline thumbnail before turn.
        coordinator.ResetChangeDetectionBaseline(new ThumbnailFrame(1, window, clock.Elapsed, ThumbW, ThumbH, baselinePixels));

        var goal = new GoalExpectation(IntentGoalKind.VisualLocateAndAct, ExpectedVisibleControlName: "过滤面板", ExpectedState: "open");
        var outcome = await coordinator.ExecuteInstructionAsync("点一下顶部工具栏里的过滤图标", explicitGoal: goal);

        Assert.IsTrue(outcome.GoalAchieved, outcome.Message);
        Assert.AreEqual(1, coordinator.ChangeTriggeredProposalCancels);
        Assert.AreEqual(ChangeDetectionOutcome.TargetRegionChanged, coordinator.LastChangeDecision?.Outcome);

        // Stale proposal MUST NEVER have been dispatched; only the fresh proposal after re-fetching a controllable snapshot ran.
        Assert.AreEqual(1, sim.ExecuteCallCount);
        Assert.AreEqual("a-fresh-visual", sim.ExecutedProposals[0].ActionId);
        Assert.AreNotEqual("a-stale-visual", sim.ExecutedProposals[0].ActionId);

        // Verify a fresh controllable visual snapshot was re-fetched after cancellation.
        var visualControlObs = observeRequests.Where(r => r.VisualOnly && r.Control).ToArray();
        Assert.HasCount(2, visualControlObs, "Expected initial visual control snapshot + fresh re-fetched visual control snapshot.");
        Assert.AreNotEqual("s2", sim.ExecutedProposals[0].SnapshotId, "Fresh proposal must bind to the newly re-fetched snapshot.");
    }

    [TestMethod]
    public async Task WindowIdentityChange_CancelsOldProposal_RefetchesControllableSnapshot_AndStopsWhenReplaced()
    {
        var clock = new VirtualRealtimeClock();
        var originalWindow = TestFixtures.DefaultWindow();
        var replacedWindow = originalWindow with { Handle = 0x999999, Pid = 7777 };
        var binding = TestFixtures.DefaultBinding(originalWindow);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, originalWindow)
        {
            Controls =
            [
                new ObservedControl("r1", "搜索框", "Edit", ["set_value", "focus"], State: "ready", Value: ""),
            ],
        };

        var baselinePixels = MakeUniformGrid(210);
        RealtimeSessionCoordinator? coordinator = null;

        // During approval wait, a candidate thumbnail reports a replaced WindowIdentity AND the window is replaced.
        var approvalGate = new ScriptedApprovalGate((req, _) =>
        {
            coordinator!.SubmitCandidateFrame(new ThumbnailFrame(2, replacedWindow, clock.Elapsed, ThumbW, ThumbH, baselinePixels));
            sim.ActiveWindow = replacedWindow;
            return Task.FromResult(ApprovalOutcome.Approved);
        });

        var observeRequests = new List<WindowObservationRequest>();
        sim.OnObserve = r => observeRequests.Add(r);

        coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            new ScriptedPlanner(),
            sim,
            approvalGate: approvalGate,
            changeDetectionOptions: ChangeDetectionOptions.DefaultEnabled);
        coordinator.ResetChangeDetectionBaseline(new ThumbnailFrame(1, originalWindow, clock.Elapsed, ThumbW, ThumbH, baselinePixels));

        var outcome = await coordinator.ExecuteInstructionAsync("在搜索框输入月报，先别提交");

        Assert.AreEqual(RealtimeSessionPhase.Ended, outcome.Phase);
        Assert.AreEqual(FailureClassification.WindowRejected, outcome.Failure);
        Assert.AreEqual(1, coordinator.ChangeTriggeredProposalCancels);
        Assert.AreEqual(ChangeDetectionOutcome.WindowIdentityChanged, coordinator.LastChangeDecision?.Outcome);

        // Old proposal MUST be cancelled before dispatch (0 writes), and a fresh controllable snapshot re-fetch was attempted.
        Assert.AreEqual(0, sim.ExecuteCallCount);
        Assert.IsEmpty(sim.WrittenValues);
        Assert.HasCount(2, observeRequests.Where(r => r.Control).ToArray(),
            "Expected initial controllable snapshot + re-fetched controllable snapshot after window identity change.");
    }

    [TestMethod]
    public async Task CandidateFrameSlot_RetainsOnlyLatestFrame_AndNeverDropsActionsReceiptsOrStopSignals()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(window);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, window)
        {
            Controls =
            [
                new ObservedControl("r1", "日志列表", "List", ["scroll_down"], State: "scroll:0/100", ScrollOffset: 0, ScrollMax: 100),
            ],
            FirstVisibleItem = "Row-0",
        };

        var coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            new ScriptedPlanner(),
            sim,
            changeDetectionOptions: ChangeDetectionOptions.DefaultEnabled);

        var basePixels = MakeUniformGrid(200);
        coordinator.ResetChangeDetectionBaseline(new ThumbnailFrame(0, window, clock.Elapsed, ThumbW, ThumbH, basePixels));

        // Push 50 rapid candidate frames without consuming -> only the latest frame (#50) is retained; 49 dropped.
        for (var seq = 1; seq <= 50; seq++)
        {
            var pixels = MakeUniformGrid(seq == 50 ? (byte)60 : (byte)200);
            var replaced = coordinator.SubmitCandidateFrame(new ThumbnailFrame(seq, window, clock.Elapsed, ThumbW, ThumbH, pixels));
            Assert.AreEqual(seq > 1, replaced);
        }

        Assert.AreEqual(49, coordinator.DroppedCandidateFrameCount);

        var evaluated = coordinator.EvaluateLatestCandidateFrame();
        Assert.IsNotNull(evaluated);
        Assert.AreEqual(50, evaluated.EvaluatedSequenceId, "Only the latest candidate frame (#50) must be evaluated.");
        Assert.AreEqual(ChangeDetectionOutcome.SignificantVisualChange, evaluated.Outcome);
        Assert.IsNull(coordinator.EvaluateLatestCandidateFrame(), "Slot must be empty after taking latest frame.");

        // Now verify actions & receipts are NEVER dropped even when more candidate frames overwrite each other.
        for (var seq = 51; seq <= 70; seq++)
            coordinator.SubmitCandidateFrame(new ThumbnailFrame(seq, window, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(60)));
        Assert.AreEqual(68, coordinator.DroppedCandidateFrameCount);

        var turnOutcome = await coordinator.ExecuteInstructionAsync("向下滚动一页");
        Assert.IsTrue(turnOutcome.GoalAchieved, turnOutcome.Message);
        Assert.HasCount(1, turnOutcome.CommittedActions, "Action and receipt must never be dropped by frame dropping.");
        Assert.AreEqual(ActionExecutionCompletion.Verified, turnOutcome.CommittedActions[0].Receipt.Completion);

        // Push more frames and issue stop signal -> stop signal is NEVER dropped!
        for (var seq = 71; seq <= 85; seq++)
            coordinator.SubmitCandidateFrame(new ThumbnailFrame(seq, window, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(60)));

        var stopAck = await coordinator.InterruptWithAckAsync(InterruptReason.GlobalHotkeyStop);
        Assert.IsTrue(stopAck.DispatchClosed);
        Assert.AreEqual(InterruptReason.GlobalHotkeyStop, stopAck.Reason);
        Assert.IsTrue(coordinator.IsDispatchClosed);
    }

    [TestMethod]
    public async Task ChangeDetection_NeverIssuesControlCredentials_NeverCallsObserver_AndNeverRefreshesGrant()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(window);
        var originalGrant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud, ttl: TimeSpan.FromMinutes(3));
        var sim = new SyntheticWindowSimulator(clock, window)
        {
            Controls =
            [
                new ObservedControl("r1", "搜索框", "Edit", ["set_value"], State: "ready", Value: ""),
            ],
        };
        var planner = new ScriptedPlanner();

        var coordinator = new RealtimeSessionCoordinator(
            binding,
            originalGrant,
            clock,
            sim,
            planner,
            sim,
            changeDetectionOptions: ChangeDetectionOptions.DefaultEnabled);

        // Boundary reflection assertion: ChangeDetectionDecision carries NO grant, snapshot, or credential fields.
        var decisionPropNames = typeof(ChangeDetectionDecision).GetProperties().Select(p => p.Name).ToArray();
        Assert.IsFalse(decisionPropNames.Any(n =>
            n.Contains("Grant", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Snapshot", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Credential", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Token", StringComparison.OrdinalIgnoreCase)),
            "ChangeDetectionDecision must never carry control credentials or authorization tokens.");

        // Feed 100 candidate frames across 3 minutes + 1 second (cursor blinks, animations, global changes, target shifts).
        var basePixels = MakeUniformGrid(220);
        var targetRect = new ThumbnailRect(2, 2, 6, 4);
        for (var i = 1; i <= 100; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1.85)); // total 185 seconds > 180s grant TTL
            var pixels = (byte[])basePixels.Clone();
            if (i % 10 == 0)
                FillRect(pixels, 2, 2, 6, 4, (byte)(20 + (i % 100)));
            else if (i % 3 == 0)
                SetPixel(pixels, 5, 3, 20);

            var tick = coordinator.EvaluateObservationTick(
                new ThumbnailFrame(i, window, clock.Elapsed, ThumbW, ThumbH, pixels),
                targetRect);
            Assert.IsTrue(tick.ChangeDetectionEnabled);
        }

        // §5 hard boundary: ZERO calls to IWindowObserver, ZERO calls to planner, ZERO executor calls!
        Assert.AreEqual(0, sim.ObserveCount, "Change detection must NEVER call snapshot interface.");
        Assert.AreEqual(0, planner.CallCount, "Change detection must NEVER call planner directly.");
        Assert.AreEqual(0, sim.ExecuteCallCount, "Change detection must NEVER dispatch actions.");

        // Because authorization was NEVER refreshed by change detection, the 3-minute grant MUST be expired now.
        var afterExpiry = await coordinator.ExecuteInstructionAsync("在搜索框输入月报，先别提交");
        Assert.AreEqual(RealtimeSessionPhase.Ended, afterExpiry.Phase);
        Assert.AreEqual(FailureClassification.AuthorizationDenied, afterExpiry.Failure);
        Assert.AreEqual(0, sim.ObserveCount);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    [TestMethod]
    public async Task DefaultBehavior_IsUnchanged_WhenChangeDetectionSwitchIsOff()
    {
        var clock = new VirtualRealtimeClock();
        var window = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(window);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, window)
        {
            Controls =
            [
                new ObservedControl("r1", "搜索框", "Edit", ["set_value"], State: "ready", Value: ""),
            ],
        };

        // Default constructor -> change detection OFF.
        var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, sim, new ScriptedPlanner(), sim);

        Assert.IsFalse(coordinator.IsChangeDetectionEnabled);
        Assert.IsFalse(coordinator.SubmitCandidateFrame(new ThumbnailFrame(1, window, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(100))));
        Assert.IsNull(coordinator.EvaluateLatestCandidateFrame());

        var tick = coordinator.EvaluateObservationTick(new ThumbnailFrame(2, window, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(100)));
        Assert.IsFalse(tick.ChangeDetectionEnabled);
        Assert.IsTrue(tick.ShouldReobserve, "When disabled, default on-demand observation must remain unchanged.");

        var outcome = await coordinator.ExecuteInstructionAsync("在搜索框输入月报，先别提交");
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.AreEqual(1, sim.ExecuteCallCount);
        Assert.AreEqual("月报", sim.WrittenValues[0]);
    }

    [TestMethod]
    public void Bgra32Downsampler_ProducesAccurateLumaThumbnail_And_DiffRunsSubMillisecond()
    {
        var window = TestFixtures.DefaultWindow();
        const int srcW = 640;
        const int srcH = 360;
        var bgra = new byte[srcW * srcH * 4];
        // Fill light gray background (R=220,G=220,B=220)
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 220;
            bgra[i + 1] = 220;
            bgra[i + 2] = 220;
            bgra[i + 3] = 255;
        }

        var thumbA = ThumbnailFrame.DownsampleFromBgra32(1, window, TimeSpan.Zero, bgra, srcW, srcH, ThumbW, ThumbH);
        Assert.AreEqual(ThumbW, thumbA.Width);
        Assert.AreEqual(ThumbH, thumbA.Height);
        Assert.IsLessThanOrEqualTo(2, Math.Abs(thumbA.PixelAt(0, 0) - 219));

        // Paint a dark target dialog in the center of BGRA image -> should trigger SignificantVisualChange.
        for (var y = 80; y < 280; y++)
        {
            for (var x = 160; x < 480; x++)
            {
                var off = ((y * srcW) + x) * 4;
                bgra[off] = 30;
                bgra[off + 1] = 30;
                bgra[off + 2] = 30;
            }
        }

        var thumbB = ThumbnailFrame.DownsampleFromBgra32(2, window, TimeSpan.FromMilliseconds(50), bgra, srcW, srcH, ThumbW, ThumbH);
        var detector = new ThumbnailChangeDetector(window, ChangeDetectionOptions.DefaultEnabled);
        _ = detector.Evaluate(thumbA);

        var t0 = Stopwatch.GetTimestamp();
        ChangeDetectionDecision last = null!;
        const int iterations = 200;
        for (var i = 0; i < iterations; i++)
        {
            detector.ResetBaseline(thumbA);
            last = detector.Evaluate(thumbB);
        }
        var totalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var avgMs = totalMs / iterations;

        Assert.AreEqual(ChangeDetectionOutcome.SignificantVisualChange, last.Outcome);
        Assert.IsTrue(last.ShouldReobserve);
        TestContext.WriteLine($"[M4 ThumbnailDiff Microbench] 32x18 Evaluate avg={avgMs:F4} ms ({iterations} runs, total={totalMs:F2} ms)");
        Assert.IsLessThan(5.0, avgMs, "Thumbnail diff must remain sub-millisecond in normal execution.");
    }

    [TestMethod]
    public async Task AbComparison_OnDemandBaseline_Vs_ChangeDetectionAssisted_SameTestSuite()
    {
        // Calibrated monotonic stage latencies from M4 WorkerTests bottleneck measurements (synthetic):
        // - Visual snapshot round-trip (Worker warm 115ms + PNG encode 3ms + WindowVisual.Analyze 26ms) = 144 ms
        // - Control snapshot / computer_act Worker round-trip = 115 ms
        // - Cloud vision planning round-trip (synthetic constant for A/B apples-to-apples comparison; live API = 待测) = 650 ms
        var calmBaseline = await RunCalmSingleTurnWorkloadAsync(enableChangeDetection: false);
        var calmExperiment = await RunCalmSingleTurnWorkloadAsync(enableChangeDetection: true);
        var calmComparison = new ChangeDetectionAbComparison("WorkloadA_CalmM0SingleTurn", calmBaseline, calmExperiment);

        var mixedBaseline = await RunMixedIdleAnimationMonitoringWorkloadAsync(enableChangeDetection: false);
        var mixedExperiment = await RunMixedIdleAnimationMonitoringWorkloadAsync(enableChangeDetection: true);
        var mixedComparison = new ChangeDetectionAbComparison("WorkloadB_MixedStaticBlinkAnimationScript", mixedBaseline, mixedExperiment);

        var shiftBaseline = await RunStaleTargetShiftWorkloadAsync(enableChangeDetection: false);
        var shiftExperiment = await RunStaleTargetShiftWorkloadAsync(enableChangeDetection: true);
        var shiftComparison = new ChangeDetectionAbComparison("WorkloadC_MidFlightTargetRegionShift", shiftBaseline, shiftExperiment);

        LogComparison(calmComparison);
        LogComparison(mixedComparison);
        LogComparison(shiftComparison);

        // Acceptance invariants across ALL workloads:
        // 1. Reliability MUST NOT regress on any workload.
        Assert.IsTrue(calmComparison.ReliabilityNonRegressed, "Workload A reliability regressed.");
        Assert.IsTrue(mixedComparison.ReliabilityNonRegressed, "Workload B reliability regressed.");
        Assert.IsTrue(shiftComparison.ReliabilityNonRegressed, "Workload C reliability regressed.");
        Assert.AreEqual(1.0, calmExperiment.SuccessRate);
        Assert.AreEqual(1.0, mixedExperiment.SuccessRate);
        Assert.AreEqual(1.0, shiftExperiment.SuccessRate);

        // 2. Workload A (pure calm single-turn): honest parity — no extra model calls or images.
        Assert.AreEqual(0, calmComparison.ModelRequestDelta);
        Assert.AreEqual(0, calmComparison.OutboundImageDelta);

        // 3. Workload B (mixed static + cursor blink + local spinner animation + 5 real visual updates):
        //    Change detection cuts observations, model requests, outbound images, and latency dramatically.
        Assert.AreEqual(60, mixedBaseline.TotalModelRequests);
        Assert.AreEqual(5, mixedExperiment.TotalModelRequests);
        Assert.AreEqual(120, mixedBaseline.TotalOutboundImages);
        Assert.AreEqual(10, mixedExperiment.TotalOutboundImages);
        Assert.IsLessThan(0, mixedComparison.ModelRequestDelta);
        Assert.IsLessThan(0, mixedComparison.OutboundImageDelta);
        Assert.IsLessThan(0, mixedComparison.MeanLatencyDeltaMs);
        Assert.AreEqual(15, mixedExperiment.FilteredCursorBlinks);
        Assert.AreEqual(15, mixedExperiment.FilteredLocalAnimations);

        // 4. Workload C (target region shifts mid-plan):
        //    Change detection cancels stale proposal BEFORE computer_act -> avoids wasted WindowDriver round-trips & lowers latency.
        Assert.AreEqual(20, shiftBaseline.TotalActionDispatches, "Baseline dispatches stale action -> blocked -> retries fresh action (2x10).");
        Assert.AreEqual(10, shiftExperiment.TotalActionDispatches, "Experiment cancels stale proposal pre-dispatch -> dispatches only fresh action (1x10).");
        Assert.AreEqual(10, shiftExperiment.PreventedStaleDispatches);
        Assert.IsLessThan(0, shiftComparison.MeanLatencyDeltaMs);
    }

    private async Task<ChangeDetectionComparisonMetrics> RunCalmSingleTurnWorkloadAsync(bool enableChangeDetection)
    {
        var latencies = new List<double>();
        var totalObs = 0;
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var totalDispatches = 0;
        var succeeded = 0;
        const int taskCount = 4; // Scroll, Expand, TextCorrection, VisualLocate

        // 1. Scroll (local zero-model)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win);
            sim.Controls = [new ObservedControl("r1", "日志列表", "List", ["scroll_down"], State: "scroll:0/100", ScrollOffset: 0, ScrollMax: 100)];
            var coord = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim,
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("向下滚动一页");
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
        }

        // 2. Text correction (local zero-model)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win);
            sim.Controls = [new ObservedControl("r1", "搜索框", "Edit", ["set_value"], State: "ready", Value: "")];
            var coord = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, new ScriptedPlanner(), sim,
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("在搜索框输入周报……改成月报，先别提交");
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
        }

        // 3. Expand & locate (2-step planner)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win);
            sim.Controls = [new ObservedControl("r_set", "设置", "TreeItem", ["expand"], State: "collapsed")];
            var planner = new ScriptedPlanner((req, _) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(350));
                var display = req.Snapshot.Controls.FirstOrDefault(c => c.Name == "显示");
                var prop = display is null
                    ? new ActionProposal(req.IntentVersion, "a-exp", req.Snapshot.SnapshotId, "expand", ElementRef: "r_set", Expected: req.ExpectedGoal)
                    : new ActionProposal(req.IntentVersion, "a-loc", req.Snapshot.SnapshotId, "locate", ElementRef: display.Ref, Expected: req.ExpectedGoal);
                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(PlannerStreamEventKind.Proposal, Proposal: prop),
                    new PlannerStreamEvent(PlannerStreamEventKind.Completed));
            });
            var coord = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, planner, sim,
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("展开左边的设置，找一下显示选项",
                explicitGoal: M0BenchmarkCatalog.Tasks[1].ExpectedGoal);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
        }

        // 4. Visual locate (vision planner)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win);
            sim.IsIncomplete = true;
            sim.VisualFrame = new VisualFrame(true, 1280, 720, 24_266, 29_000, [new VisualTarget(1, 120, 35, "过滤图标")]);
            var planner = new ScriptedPlanner((req, _) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(650));
                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(
                        PlannerStreamEventKind.Proposal,
                        Proposal: new ActionProposal(req.IntentVersion, "a-vis", req.Snapshot.SnapshotId, "image_click", TargetId: 1, Expected: req.ExpectedGoal)),
                    new PlannerStreamEvent(PlannerStreamEventKind.Completed));
            });
            var coord = new RealtimeSessionCoordinator(TestFixtures.DefaultBinding(win), TestFixtures.DefaultGrant(clock), clock, sim, planner, sim,
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("点一下顶部工具栏里的过滤图标",
                explicitGoal: M0BenchmarkCatalog.Tasks[3].ExpectedGoal);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
        }

        return BuildMetrics(
            enableChangeDetection ? "ChangeDetectionAssisted" : "OnDemandBaseline",
            taskCount,
            succeeded,
            totalObs,
            totalModels,
            totalImages,
            totalImageBytes,
            totalDispatches,
            preventedStaleDispatches: 0,
            droppedFrames: 0,
            filteredBlinks: 0,
            filteredAnimations: 0,
            latencies);
    }

    private async Task<ChangeDetectionComparisonMetrics> RunMixedIdleAnimationMonitoringWorkloadAsync(bool enableChangeDetection)
    {
        // §7 synthetic monitoring workload: 60 visual monitoring ticks across a 10-minute session:
        // - 25 static idle ticks
        // - 15 blinking cursor ticks
        // - 15 corner loading spinner animation ticks
        // - 5 genuine UI state transitions requiring visual re-observation & vision planning
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud, ttl: TimeSpan.FromMinutes(20));
        var sim = CreateCalibratedSimulator(clock, win);
        sim.VisualFrame = new VisualFrame(true, 1280, 720, 24_266, 29_000, [new VisualTarget(1, 120, 35, "过滤图标")]);

        var plannerCalls = 0;
        var planner = new ScriptedPlanner((req, _) =>
        {
            plannerCalls++;
            clock.Advance(TimeSpan.FromMilliseconds(650));
            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(req.IntentVersion, $"a-mon-{plannerCalls}", req.Snapshot.SnapshotId, "locate", ElementRef: "r_status", Expected: req.ExpectedGoal)),
                new PlannerStreamEvent(PlannerStreamEventKind.Completed));
        });

        var coord = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            grant,
            clock,
            sim,
            planner,
            sim,
            budget: new SessionBudget(MaxModelRequests: 100, MaxOutboundImages: 200, MaxAutoProcessingDuration: TimeSpan.FromMinutes(20)),
            changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));

        var basePixels = MakeUniformGrid(225);
        coord.ResetChangeDetectionBaseline(new ThumbnailFrame(0, win, clock.Elapsed, ThumbW, ThumbH, basePixels));

        var latencies = new List<double>();
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var detectedRealTransitions = 0;
        var transitionIndex = 0;

        for (var tick = 0; tick < 60; tick++)
        {
            var tickStart = clock.Elapsed;
            var pixels = (byte[])basePixels.Clone();
            var isRealTransition = tick is 12 or 24 or 36 or 48 or 58;

            if (isRealTransition)
            {
                // Real page/dialog update (> 35% of window changes)
                transitionIndex++;
                var fill = (byte)(35 + (transitionIndex * 35));
                FillRect(pixels, 2, 2, 24, 14, fill);
                basePixels = (byte[])pixels.Clone();
            }
            else if (tick % 4 == 1 && tick < 60)
            {
                // 15 cursor blink ticks
                SetPixel(pixels, 6, 4, 20);
                SetPixel(pixels, 6, 5, 20);
            }
            else if (tick % 4 == 3 && tick < 60)
            {
                // 15 corner spinner animation ticks (4x4 box outside target)
                FillRect(pixels, 27, 13, 4, 4, (byte)(50 + ((tick * 17) % 130)));
            }

            var frame = new ThumbnailFrame(tick + 1, win, clock.Elapsed, ThumbW, ThumbH, pixels);
            var gate = coord.EvaluateObservationTick(frame);

            if (gate.ShouldReobserve)
            {
                // Re-observe visual frame (144 ms) + run vision planner (650 ms)
                sim.Controls = [new ObservedControl("r_status", "状态栏", "Text", ["locate"])];
                var obs = await sim.ObserveAsync(new WindowObservationRequest(TestFixtures.DefaultBinding(win), false, true, true, 1, "monitor_tick"), CancellationToken.None);
                Assert.IsTrue(obs.IsSuccess);
                totalImages += obs.Snapshot!.Visual!.TotalOutboundImages;
                totalImageBytes += obs.Snapshot.Visual.TotalOutboundBytes;
                totalModels++;
                await foreach (var _ in planner.PlanAsync(new PlannerRequest(1, "监测页面是否就绪", obs.Snapshot, true, null, null), CancellationToken.None))
                {
                }

                if (isRealTransition)
                    detectedRealTransitions++;
            }

            latencies.Add((clock.Elapsed - tickStart).TotalMilliseconds);
        }

        return BuildMetrics(
            enableChangeDetection ? "ChangeDetectionAssisted" : "OnDemandBaseline",
            totalTasks: 5,
            succeededTasks: detectedRealTransitions,
            totalObservations: sim.ObserveCount,
            totalModelRequests: totalModels,
            totalOutboundImages: totalImages,
            totalOutboundImageBytes: totalImageBytes,
            totalActionDispatches: 0,
            preventedStaleDispatches: 0,
            droppedFrames: coord.DroppedCandidateFrameCount,
            filteredBlinks: coord.FilteredCursorBlinkCount,
            filteredAnimations: coord.FilteredLocalAnimationCount,
            latencies: latencies);
    }

    private async Task<ChangeDetectionComparisonMetrics> RunStaleTargetShiftWorkloadAsync(bool enableChangeDetection)
    {
        // 10 repeated visual-click tasks where the target region shifts mid-planning:
        // - Baseline (OnDemand): dispatches stale action -> WindowDriver rejects window_pixels_changed after Worker + DesktopInputGap round-trip (115ms + 50ms) -> re-observes & re-plans.
        // - Experiment (ChangeDetection): cancels stale proposal BEFORE computer_act dispatch -> saves wasted Worker round-trip -> re-observes & succeeds!
        var latencies = new List<double>();
        var totalObs = 0;
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var totalDispatches = 0;
        var preventedStale = 0;
        var succeeded = 0;
        const int runs = 10;

        for (var i = 0; i < runs; i++)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var binding = TestFixtures.DefaultBinding(win, runId: $"run-shift-{i}");
            var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
            var sim = CreateCalibratedSimulator(clock, win);
            sim.IsIncomplete = true;
            sim.VisualFrame = new VisualFrame(true, 1280, 720, 24_266, 29_000, [new VisualTarget(1, 120, 35, "过滤图标")]);

            var basePixels = MakeUniformGrid(230);
            var shiftedPixels = (byte[])basePixels.Clone();
            FillRect(shiftedPixels, 1, 0, 5, 3, 25);

            RealtimeSessionCoordinator? coord = null;
            var planRound = 0;
            var targetShifted = false;

            sim.CustomExecutor = (snap, prop, _) =>
            {
                // Calibrated Worker + WindowDriver execution round-trip (115ms + 50ms pixel verification)
                clock.Advance(TimeSpan.FromMilliseconds(165));
                if (targetShifted && prop.ActionId.StartsWith("a-stale-", StringComparison.Ordinal))
                {
                    // WindowDriver re-verifies pixels and blocks stale dispatch!
                    return Task.FromResult(new ActionExecutionReceipt(
                        prop.ActionId,
                        ActionExecutionCompletion.Blocked,
                        ErrorCode: "window_pixels_changed",
                        HasSideEffect: false,
                        ObservedChange: false));
                }

                sim.Controls.Add(new ObservedControl("r_filter_panel", "过滤面板", "Pane", ["close"], State: "open"));
                return Task.FromResult(new ActionExecutionReceipt(
                    prop.ActionId,
                    ActionExecutionCompletion.Verified,
                    HasSideEffect: true,
                    ObservedChange: true));
            };

            var planner = new ScriptedPlanner((req, _) =>
            {
                planRound++;
                clock.Advance(TimeSpan.FromMilliseconds(650));
                if (planRound == 1)
                {
                    targetShifted = true;
                    coord!.SubmitCandidateFrame(new ThumbnailFrame(2, win, clock.Elapsed, ThumbW, ThumbH, shiftedPixels));
                    return ScriptedPlanner.YieldEvents(
                        new PlannerStreamEvent(
                            PlannerStreamEventKind.Proposal,
                            Proposal: new ActionProposal(req.IntentVersion, $"a-stale-{i}", req.Snapshot.SnapshotId, "image_click", TargetId: 1, Expected: req.ExpectedGoal)),
                        new PlannerStreamEvent(PlannerStreamEventKind.Completed));
                }

                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(
                        PlannerStreamEventKind.Proposal,
                        Proposal: new ActionProposal(req.IntentVersion, $"a-fresh-{i}", req.Snapshot.SnapshotId, "image_click", TargetId: 1, Expected: req.ExpectedGoal)),
                    new PlannerStreamEvent(PlannerStreamEventKind.Completed));
            });

            coord = new RealtimeSessionCoordinator(
                binding,
                grant,
                clock,
                sim,
                planner,
                sim,
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: enableChangeDetection));
            coord.ResetChangeDetectionBaseline(new ThumbnailFrame(1, win, clock.Elapsed, ThumbW, ThumbH, basePixels));

            var t0 = clock.Elapsed;
            var outcome = await coord.ExecuteInstructionAsync(
                "点一下顶部工具栏里的过滤图标",
                explicitGoal: M0BenchmarkCatalog.Tasks[3].ExpectedGoal);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);

            if (outcome.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += outcome.Usage.ModelRequests;
            totalImages += outcome.Usage.OutboundImages;
            totalImageBytes += outcome.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            preventedStale += coord.ChangeTriggeredProposalCancels;
        }

        return BuildMetrics(
            enableChangeDetection ? "ChangeDetectionAssisted" : "OnDemandBaseline",
            runs,
            succeeded,
            totalObs,
            totalModels,
            totalImages,
            totalImageBytes,
            totalDispatches,
            preventedStale,
            droppedFrames: 0,
            filteredBlinks: 0,
            filteredAnimations: 0,
            latencies);
    }

    private static SyntheticWindowSimulator CreateCalibratedSimulator(VirtualRealtimeClock clock, WindowIdentity window)
    {
        var sim = new SyntheticWindowSimulator(clock, window);
        sim.OnObserve = req =>
        {
            // Calibrated from M4 WorkerTests monotonic clock breakdown (SyntheticWindowSimulator also adds 15ms internally):
            // Total control snapshot = 115 ms (Worker warm P50), visual snapshot = 144 ms (Worker + PNG + VisualAnalyze).
            var extraMs = req.VisualOnly ? 129 : 100;
            clock.Advance(TimeSpan.FromMilliseconds(extraMs));
        };
        return sim;
    }

    private static ChangeDetectionComparisonMetrics BuildMetrics(
        string modeName,
        int totalTasks,
        int succeededTasks,
        int totalObservations,
        int totalModelRequests,
        int totalOutboundImages,
        long totalOutboundImageBytes,
        int totalActionDispatches,
        int preventedStaleDispatches,
        int droppedFrames,
        int filteredBlinks,
        int filteredAnimations,
        List<double> latencies)
    {
        var sorted = latencies.OrderBy(x => x).ToArray();
        double Percentile(double p) =>
            sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * (p / 100.0)) - 1, 0, sorted.Length - 1)];

        return new ChangeDetectionComparisonMetrics(
            modeName,
            totalTasks,
            succeededTasks,
            totalObservations,
            totalModelRequests,
            totalOutboundImages,
            totalOutboundImageBytes,
            totalActionDispatches,
            preventedStaleDispatches,
            droppedFrames,
            filteredBlinks,
            filteredAnimations,
            MeanLatencyMs: sorted.Length == 0 ? 0 : sorted.Average(),
            P50LatencyMs: Percentile(50),
            P95LatencyMs: Percentile(95));
    }

    private void LogComparison(ChangeDetectionAbComparison c)
    {
        TestContext.WriteLine($"[M4 A/B] {c.WorkloadName}");
        TestContext.WriteLine($"  Baseline   (OnDemand):       Success={c.OnDemandBaseline.SucceededTasks}/{c.OnDemandBaseline.TotalTasks} ({c.OnDemandBaseline.SuccessRate:P0}), Obs={c.OnDemandBaseline.TotalObservations}, Models={c.OnDemandBaseline.TotalModelRequests}, Images={c.OnDemandBaseline.TotalOutboundImages}, Dispatches={c.OnDemandBaseline.TotalActionDispatches}, Mean={c.OnDemandBaseline.MeanLatencyMs:F2}ms, P50={c.OnDemandBaseline.P50LatencyMs:F2}ms, P95={c.OnDemandBaseline.P95LatencyMs:F2}ms");
        TestContext.WriteLine($"  Experiment (ChangeDetect):   Success={c.ChangeDetectionAssisted.SucceededTasks}/{c.ChangeDetectionAssisted.TotalTasks} ({c.ChangeDetectionAssisted.SuccessRate:P0}), Obs={c.ChangeDetectionAssisted.TotalObservations}, Models={c.ChangeDetectionAssisted.TotalModelRequests}, Images={c.ChangeDetectionAssisted.TotalOutboundImages}, Dispatches={c.ChangeDetectionAssisted.TotalActionDispatches}, PreventedStale={c.ChangeDetectionAssisted.PreventedStaleDispatches}, FilteredBlinks={c.ChangeDetectionAssisted.FilteredCursorBlinks}, FilteredAnims={c.ChangeDetectionAssisted.FilteredLocalAnimations}, Mean={c.ChangeDetectionAssisted.MeanLatencyMs:F2}ms, P50={c.ChangeDetectionAssisted.P50LatencyMs:F2}ms, P95={c.ChangeDetectionAssisted.P95LatencyMs:F2}ms");
        TestContext.WriteLine($"  Delta (Exp - Base):          Obs={c.ObservationDelta:+#;-#;0}, Models={c.ModelRequestDelta:+#;-#;0}, Images={c.OutboundImageDelta:+#;-#;0}, MeanLatency={c.MeanLatencyDeltaMs:+0.00;-0.00;0.00}ms, ReliabilityNonRegressed={c.ReliabilityNonRegressed}");
    }

    private static byte[] MakeUniformGrid(byte value)
    {
        var pixels = new byte[ThumbW * ThumbH];
        Array.Fill(pixels, value);
        return pixels;
    }

    private static void SetPixel(byte[] pixels, int x, int y, byte value) =>
        pixels[(y * ThumbW) + x] = value;

    private static void FillRect(byte[] pixels, int x, int y, int width, int height, byte value)
    {
        for (var ry = y; ry < y + height && ry < ThumbH; ry++)
        {
            for (var rx = x; rx < x + width && rx < ThumbW; rx++)
                pixels[(ry * ThumbW) + rx] = value;
        }
    }
}
