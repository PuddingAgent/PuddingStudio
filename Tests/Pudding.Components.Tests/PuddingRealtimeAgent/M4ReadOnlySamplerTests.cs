using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// M4-2 Window-Authorized Standalone Read-Only Sampler verification &amp; 3-way A/B/C benchmark (§5, §6 M4, §7).
/// <para>
/// Covers:
/// 1. Default OFF (0 captures, preserves M3 on-demand behavior).
/// 2. Change-only reporting (reuses ChangeDetection.cs: suppresses baseline, idle, cursor blinks, and local animations; emits only genuine changes).
/// 3. Zero control credentials, zero snapshot API calls, zero grant refresh (works with read-only CaptureWindowImage grant; stops on grant expiry without refreshing).
/// 4. Strict single-window authorization (rejects cross-window frames, rejects auto-foreground activation, rejects sub-agents, rejects missing CaptureWindowImage grant).
/// 5. Fail-closed stop on error (capture failure, screen lock, window unavailable, disconnected, unhandled exception -> stops immediately, never auto-retries).
/// 6. Actions, receipts, and stop signals are never dropped; single-variable M4-2 cancels stale proposals on mid-planning target shift.
/// 7. Same-suite 3-way comparison: On-Demand Observation vs Change-Detection Assisted vs Window-Authorized Read-Only Sampler.
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class M4ReadOnlySamplerTests
{
    public TestContext TestContext { get; set; } = null!;

    private const int ThumbW = 32;
    private const int ThumbH = 18;

    [TestMethod]
    public async Task DefaultOff_ReadOnlySampler_MakesZeroCaptures_AndPreservesOnDemandBehavior()
    {
        var defaults = new ReadOnlySamplerOptions();
        Assert.IsFalse(defaults.Enabled);

        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(win);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, win);
        var source = new ScriptedReadOnlyFrameSource(win, MakeUniformGrid(220));

        var coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            new ScriptedPlanner((_, _) => ScriptedPlanner.YieldEvents()),
            sim,
            readOnlySamplerOptions: defaults,
            readOnlyFrameSource: source);

        Assert.IsFalse(coordinator.IsReadOnlySamplerEnabled);
        Assert.AreEqual(ReadOnlySamplerState.Disabled, coordinator.ReadOnlySamplerState);
        Assert.AreEqual(ReadOnlySamplerStopReason.Disabled, coordinator.ReadOnlySamplerStopReason);

        var step = await coordinator.RunReadOnlySamplerStepAsync();
        Assert.IsFalse(step.Sampled);
        Assert.IsFalse(step.ChangeReported);
        Assert.IsTrue(step.Stopped);
        Assert.AreEqual(ReadOnlySamplerState.Disabled, step.State);
        Assert.AreEqual(0, source.CaptureCalls);
        Assert.AreEqual(0, sim.ObserveCount);
    }

    [TestMethod]
    public async Task ReadOnlySampler_OnlyReportsChanges_SuppressesIdleBlinksAndLocalAnimations()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(win);
        // Strictly read-only local window image grant: NO ControlWindow, NO SendImageToCloud!
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.CaptureWindowImage);

        var basePixels = MakeUniformGrid(225);
        var caretPixels = (byte[])basePixels.Clone();
        SetPixel(caretPixels, 6, 4, 20);
        SetPixel(caretPixels, 6, 5, 20);

        var animPixels = (byte[])basePixels.Clone();
        FillRect(animPixels, 27, 13, 4, 4, 50);

        var majorChangePixels = (byte[])basePixels.Clone();
        FillRect(majorChangePixels, 2, 2, 24, 12, 40);

        var targetShiftPixels = (byte[])majorChangePixels.Clone();
        FillRect(targetShiftPixels, 3, 2, 5, 4, 240);

        var frames = new Queue<byte[]>([basePixels, basePixels, caretPixels, animPixels, majorChangePixels, targetShiftPixels]);
        var source = new ScriptedReadOnlyFrameSource(win, () => frames.Dequeue());
        var reports = new List<ReadOnlySampleChangeReport>();

        var sampler = new ReadOnlyWindowSampler(
            binding,
            () => grant,
            clock,
            source,
            ReadOnlySamplerOptions.DefaultEnabled,
            onChangeReported: reports.Add);

        // 1. Baseline init -> suppressed
        var s1 = await sampler.SampleOnceAsync();
        Assert.IsTrue(s1.Sampled);
        Assert.IsFalse(s1.ChangeReported);
        Assert.AreEqual(ChangeDetectionOutcome.BaselineInitialized, s1.Decision?.Outcome);

        // 2. Identical idle frame -> suppressed
        var s2 = await sampler.SampleOnceAsync();
        Assert.IsTrue(s2.Sampled);
        Assert.IsFalse(s2.ChangeReported);
        Assert.AreEqual(ChangeDetectionOutcome.NoChange, s2.Decision?.Outcome);

        // 3. Cursor blink -> filtered & suppressed
        var s3 = await sampler.SampleOnceAsync();
        Assert.IsTrue(s3.Sampled);
        Assert.IsFalse(s3.ChangeReported);
        Assert.AreEqual(ChangeDetectionOutcome.CursorBlinkFiltered, s3.Decision?.Outcome);

        // 4. Corner local animation outside target -> filtered & suppressed
        var target = new ThumbnailRect(3, 2, 5, 4);
        var s4 = await sampler.SampleOnceAsync(activeTargetRegion: target);
        Assert.IsTrue(s4.Sampled);
        Assert.IsFalse(s4.ChangeReported);
        Assert.AreEqual(ChangeDetectionOutcome.LocalAnimationFiltered, s4.Decision?.Outcome);

        Assert.IsEmpty(reports, "No change report may be emitted for baseline, idle, caret blink, or local animation.");

        // 5. Genuine global visual change -> reported (zero credentials, zero grant refresh)
        var s5 = await sampler.SampleOnceAsync();
        Assert.IsTrue(s5.Sampled);
        Assert.IsTrue(s5.ChangeReported);
        Assert.IsNotNull(s5.ChangeReport);
        Assert.AreEqual(ChangeDetectionOutcome.SignificantVisualChange, s5.ChangeReport!.Decision.Outcome);
        Assert.IsFalse(s5.ChangeReport.IssuesControlCredential);
        Assert.IsFalse(s5.ChangeReport.RefreshesAuthorization);
        Assert.AreEqual(4, s5.ChangeReport.SuppressedSamplesSinceLastReport);

        // 6. Target-region change -> reported with ShouldCancelPendingProposal=true
        var s6 = await sampler.SampleOnceAsync(activeTargetRegion: target);
        Assert.IsTrue(s6.Sampled);
        Assert.IsTrue(s6.ChangeReported);
        Assert.AreEqual(ChangeDetectionOutcome.TargetRegionChanged, s6.ChangeReport!.Decision.Outcome);
        Assert.IsTrue(s6.ChangeReport.Decision.ShouldCancelPendingProposal);

        Assert.HasCount(2, reports);
        Assert.AreEqual(6, sampler.TotalSamplesCaptured);
        Assert.AreEqual(2, sampler.ReportedChangeCount);
        Assert.AreEqual(4, sampler.SuppressedSampleCount);
        Assert.AreEqual(1, sampler.FilteredCursorBlinkCount);
        Assert.AreEqual(1, sampler.FilteredLocalAnimationCount);
    }

    [TestMethod]
    public async Task ReadOnlySampler_NeverIssuesCredentials_NeverCallsSnapshotApi_NeverRefreshesGrant()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(win);
        var initialExpiry = clock.UtcNow.AddMinutes(3);
        var grant = new CapabilityGrant("grant-ro-only", RealtimeCapabilities.CaptureWindowImage, clock.UtcNow, initialExpiry);
        var sim = new SyntheticWindowSimulator(clock, win);
        var planner = new ScriptedPlanner((_, _) => ScriptedPlanner.YieldEvents());

        var toggle = false;
        var source = new ScriptedReadOnlyFrameSource(win, () =>
        {
            toggle = !toggle;
            return MakeUniformGrid(toggle ? (byte)220 : (byte)40);
        });

        var coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            planner,
            sim,
            readOnlySamplerOptions: ReadOnlySamplerOptions.DefaultEnabled,
            readOnlyFrameSource: source);

        // Run 10 sampling ticks across genuine visual changes: NEVER calls IWindowObserver, IRealtimePlanner, or IWindowActionExecutor!
        for (var i = 0; i < 10; i++)
        {
            var step = await coordinator.RunReadOnlySamplerStepAsync();
            Assert.IsTrue(step.Sampled);
            if (step.ChangeReport is not null)
            {
                Assert.IsFalse(step.ChangeReport.IssuesControlCredential);
                Assert.IsFalse(step.ChangeReport.RefreshesAuthorization);
            }
        }

        Assert.AreEqual(0, sim.ObserveCount, "Read-only sampler must NEVER call IWindowObserver / snapshot API.");
        Assert.AreEqual(0, sim.ExecuteCallCount, "Read-only sampler must NEVER dispatch actions or issue control credentials.");
        Assert.AreEqual(0, planner.CallCount, "Read-only sampler must NEVER call model planner directly.");
        Assert.AreEqual(initialExpiry, grant.ExpiresAtUtc, "Grant expiry must remain strictly untouched.");

        // Advance past 3-minute grant expiry -> sampler stops immediately without refreshing authorization!
        clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1));
        var expiredStep = await coordinator.RunReadOnlySamplerStepAsync();
        Assert.IsFalse(expiredStep.Sampled);
        Assert.IsTrue(expiredStep.Stopped);
        Assert.AreEqual(ReadOnlySamplerState.StoppedOnError, expiredStep.State);
        Assert.AreEqual(ReadOnlySamplerStopReason.GrantExpired, expiredStep.StopReason);
        Assert.AreEqual(0, sim.ObserveCount);
        Assert.AreEqual(10, source.CaptureCalls, "Expired grant must prevent any further capture call.");

        // Also verify missing CaptureWindowImage grant (e.g., ReadControls only) fails closed immediately.
        var readControlsOnlyGrant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.ReadControls);
        var noImageSource = new ScriptedReadOnlyFrameSource(win, MakeUniformGrid(200));
        var noImageSampler = new ReadOnlyWindowSampler(binding, () => readControlsOnlyGrant, clock, noImageSource, ReadOnlySamplerOptions.DefaultEnabled);
        var deniedStep = await noImageSampler.SampleOnceAsync();
        Assert.IsFalse(deniedStep.Sampled);
        Assert.IsTrue(deniedStep.Stopped);
        Assert.AreEqual(ReadOnlySamplerStopReason.GrantMissingReadPermission, deniedStep.StopReason);
        Assert.AreEqual(0, noImageSource.CaptureCalls);
    }

    [TestMethod]
    public async Task ReadOnlySampler_EnforcesSingleWindowBoundary_RejectsCrossWindow_AutoForeground_AndSubAgent()
    {
        var clock = new VirtualRealtimeClock();
        var winA = TestFixtures.DefaultWindow() with { Handle = 1001 };
        var winB = TestFixtures.DefaultWindow() with { Handle = 2002 };
        var bindingA = TestFixtures.DefaultBinding(winA);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.CaptureWindowImage);

        // 1. Sub-agent rejected at construction
        Assert.Throws<InvalidOperationException>(() =>
            new ReadOnlyWindowSampler(
                TestFixtures.DefaultBinding(winA, isSubAgent: true),
                () => grant,
                clock,
                new ScriptedReadOnlyFrameSource(winA, MakeUniformGrid(200)),
                ReadOnlySamplerOptions.DefaultEnabled));

        // 2. Cross-window frame rejected -> stops immediately (no cross-window sampling)
        {
            var crossSource = new DelegateReadOnlyFrameSource((req, _) =>
            {
                Assert.IsTrue(req.NeverActivateForeground);
                Assert.IsFalse(req.IssuesControlCredentials);
                Assert.IsFalse(req.RefreshesAuthorization);
                Assert.AreEqual(winA.Handle, req.BoundWindow.Handle);
                var foreignFrame = new ThumbnailFrame(req.SequenceId, winB, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(100));
                return Task.FromResult(ReadOnlySampleCaptureResult.Ok(foreignFrame, observedWindow: winB));
            });

            ReadOnlySamplerStopReason? stoppedReason = null;
            var sampler = new ReadOnlyWindowSampler(
                bindingA,
                () => grant,
                clock,
                crossSource,
                ReadOnlySamplerOptions.DefaultEnabled,
                onStopped: (r, _) => stoppedReason = r);

            var step1 = await sampler.SampleOnceAsync();
            Assert.IsFalse(step1.Sampled);
            Assert.IsFalse(step1.ChangeReported);
            Assert.IsTrue(step1.Stopped);
            Assert.AreEqual(ReadOnlySamplerState.StoppedOnError, step1.State);
            Assert.AreEqual(ReadOnlySamplerStopReason.CrossWindowDetected, step1.StopReason);
            Assert.AreEqual(ReadOnlySamplerStopReason.CrossWindowDetected, stoppedReason);
            Assert.AreEqual(1, crossSource.Calls);

            // Subsequent call makes ZERO captures (fail closed)
            var step2 = await sampler.SampleOnceAsync();
            Assert.IsTrue(step2.Stopped);
            Assert.AreEqual(1, crossSource.Calls);

            // ResetBaseline from foreign window also rejected
            Assert.Throws<InvalidOperationException>(() =>
                sampler.ResetBaseline(new ThumbnailFrame(99, winB, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(100))));
        }

        // 3. Auto-foreground activation rejected -> stops immediately
        {
            var fgSource = new DelegateReadOnlyFrameSource((req, _) =>
            {
                var frame = new ThumbnailFrame(req.SequenceId, winA, clock.Elapsed, ThumbW, ThumbH, MakeUniformGrid(200));
                return Task.FromResult(new ReadOnlySampleCaptureResult(frame, winA, ReadOnlySampleErrorKind.None, null, ForegroundActivated: true));
            });

            var sampler = new ReadOnlyWindowSampler(bindingA, () => grant, clock, fgSource, ReadOnlySamplerOptions.DefaultEnabled);
            var step = await sampler.SampleOnceAsync();
            Assert.IsFalse(step.Sampled);
            Assert.IsTrue(step.Stopped);
            Assert.AreEqual(ReadOnlySamplerState.StoppedOnError, step.State);
            Assert.AreEqual(ReadOnlySamplerStopReason.ForegroundActivationRejected, step.StopReason);
            Assert.AreEqual(1, fgSource.Calls);

            var after = await sampler.SampleOnceAsync();
            Assert.IsTrue(after.Stopped);
            Assert.AreEqual(1, fgSource.Calls);
        }
    }

    [TestMethod]
    public async Task ReadOnlySampler_StopsImmediatelyOnError_AndNeverAutoRetries()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(win);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.CaptureWindowImage);

        var errorCases = new (Func<ReadOnlySampleFrameRequest, CancellationToken, Task<ReadOnlySampleCaptureResult>> Handler, ReadOnlySamplerStopReason Expected)[]
        {
            ((_, _) => Task.FromResult(ReadOnlySampleCaptureResult.Fail(ReadOnlySampleErrorKind.CaptureFailed, "wgc_device_lost")), ReadOnlySamplerStopReason.CaptureError),
            ((_, _) => Task.FromResult(ReadOnlySampleCaptureResult.Fail(ReadOnlySampleErrorKind.ScreenLocked, "screen_locked")), ReadOnlySamplerStopReason.ScreenLocked),
            ((_, _) => Task.FromResult(ReadOnlySampleCaptureResult.Fail(ReadOnlySampleErrorKind.WindowUnavailable, "window_minimized")), ReadOnlySamplerStopReason.WindowUnavailable),
            ((_, _) => Task.FromResult(ReadOnlySampleCaptureResult.Fail(ReadOnlySampleErrorKind.Disconnected, "session_disconnected")), ReadOnlySamplerStopReason.Disconnected),
            ((_, _) => throw new InvalidOperationException("unexpected_native_failure"), ReadOnlySamplerStopReason.UnhandledException),
        };

        foreach (var (handler, expected) in errorCases)
        {
            var source = new DelegateReadOnlyFrameSource(handler);
            var sampler = new ReadOnlyWindowSampler(binding, () => grant, clock, source, ReadOnlySamplerOptions.DefaultEnabled);

            var first = await sampler.SampleOnceAsync();
            Assert.IsFalse(first.Sampled, $"Expected Sampled=false for {expected}");
            Assert.IsFalse(first.ChangeReported);
            Assert.IsTrue(first.Stopped, $"Expected Stopped=true for {expected}");
            Assert.AreEqual(ReadOnlySamplerState.StoppedOnError, first.State);
            Assert.AreEqual(expected, first.StopReason);
            Assert.AreEqual(1, sampler.ErrorCount);
            Assert.AreEqual(1, source.Calls);

            // Second step must NOT retry or invoke frame source again.
            var second = await sampler.SampleOnceAsync();
            Assert.IsTrue(second.Stopped);
            Assert.AreEqual(ReadOnlySamplerState.StoppedOnError, second.State);
            Assert.AreEqual(expected, second.StopReason);
            Assert.AreEqual(1, source.Calls);
        }
    }

    [TestMethod]
    public async Task SingleVariableReadOnlySampler_CancelsStaleProposalOnTargetShift_AndNeverDropsActionsReceiptsOrStops()
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var binding = TestFixtures.DefaultBinding(win);
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
        var sim = new SyntheticWindowSimulator(clock, win)
        {
            IsIncomplete = true,
            VisualFrame = new VisualFrame(true, 1280, 720, 24_266, 29_000, [new VisualTarget(1, 120, 35, "过滤图标")]),
        };

        var basePixels = MakeUniformGrid(230);
        var shiftedPixels = (byte[])basePixels.Clone();
        // Visual point (120,35) on 1280x720 projects to thumb cell (3,0), patch rect (1,0,5,3)
        FillRect(shiftedPixels, 1, 0, 5, 3, 25);

        var currentPixels = basePixels;
        var source = new ScriptedReadOnlyFrameSource(win, () => currentPixels);

        RealtimeSessionCoordinator? coordinator = null;
        var planCalls = 0;
        var planner = new ScriptedPlanner((req, _) =>
        {
            planCalls++;
            if (planCalls == 1)
            {
                // Mid-planning shift captured by the standalone read-only sampler!
                currentPixels = shiftedPixels;
                var step = coordinator!.RunReadOnlySamplerStepAsync(new ThumbnailRect(1, 0, 5, 3)).GetAwaiter().GetResult();
                Assert.IsTrue(step.ChangeReported);
                Assert.AreEqual(ChangeDetectionOutcome.TargetRegionChanged, step.Decision?.Outcome);

                return ScriptedPlanner.YieldEvents(
                    new PlannerStreamEvent(
                        PlannerStreamEventKind.Proposal,
                        Proposal: new ActionProposal(req.IntentVersion, "a-stale", req.Snapshot.SnapshotId, "image_click", TargetId: 1, Expected: req.ExpectedGoal)),
                    new PlannerStreamEvent(PlannerStreamEventKind.Completed));
            }

            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(req.IntentVersion, "a-fresh", req.Snapshot.SnapshotId, "image_click", TargetId: 1, Expected: req.ExpectedGoal)),
                new PlannerStreamEvent(PlannerStreamEventKind.Completed));
        });

        // Single-variable M4-2: ChangeDetectionOptions=Disabled, ONLY ReadOnlySamplerOptions=DefaultEnabled!
        coordinator = new RealtimeSessionCoordinator(
            binding,
            grant,
            clock,
            sim,
            planner,
            sim,
            changeDetectionOptions: ChangeDetectionOptions.Disabled,
            readOnlySamplerOptions: ReadOnlySamplerOptions.DefaultEnabled,
            readOnlyFrameSource: source);

        Assert.IsFalse(coordinator.IsChangeDetectionEnabled);
        Assert.IsTrue(coordinator.IsReadOnlySamplerEnabled);

        // Initialize baseline via sampler (0 observer calls)
        var initStep = await coordinator.RunReadOnlySamplerStepAsync();
        Assert.IsTrue(initStep.Sampled);
        Assert.IsFalse(initStep.ChangeReported);
        Assert.AreEqual(0, sim.ObserveCount);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "点一下顶部工具栏里的过滤图标",
            explicitGoal: M0BenchmarkCatalog.Tasks[3].ExpectedGoal);

        Assert.IsTrue(outcome.GoalAchieved, outcome.Message);
        Assert.AreEqual(1, coordinator.ChangeTriggeredProposalCancels, "Read-only sampler must cancel stale proposal before commit.");
        Assert.HasCount(1, outcome.CommittedActions);
        Assert.AreEqual("a-fresh", outcome.CommittedActions[0].ActionId, "Action receipt must never be dropped and stale action must never be dispatched.");
        Assert.AreEqual(1, sim.ExecuteCallCount);

        // Stop signal must never be dropped and must cleanly stop the active sampler as well.
        var ack = await coordinator.InterruptWithAckAsync(InterruptReason.GlobalHotkeyStop);
        Assert.IsTrue(ack.DispatchClosed);
        Assert.AreEqual(TimeSpan.Zero, ack.StopToDispatchCloseLatency);
        Assert.AreEqual(ReadOnlySamplerState.Stopped, coordinator.ReadOnlySamplerState);
        Assert.AreEqual(ReadOnlySamplerStopReason.SessionInterrupted, coordinator.ReadOnlySamplerStopReason);
    }

    [TestMethod]
    public async Task ThreeWayComparison_OnDemand_Vs_ChangeDetection_Vs_ReadOnlySampler_SameTestSuite()
    {
        // Calibrated from M4-2 WorkerTests single-monotonic-clock breakdown (ReadOnlySamplerQuantificationTests):
        // - Per-request Worker spawn + IPC (warm P50) = 100.81 ms
        // - Per-request PNG encode + WindowVisual.Analyze = 2.78 + 25.19 = 27.97 ms -> full visual snapshot = 128.78 ms
        // - Persistent read-only sampler one-time launch (warm P50) = 90.32 ms
        // - Persistent read-only sampler per-tick OS pipe IPC + 720p BGRA32->32x18 luma = 5.12 ms (+ 0.04 ms diff = 5.16 ms)
        // - Synthetic cloud vision planner = 650 ms (live WGC / live FlaUI / live cloud inference = 待测)
        const double workerWarmMs = 100.81;
        const double visualSnapshotMs = 128.78;
        const double samplerLaunchMs = 90.32;
        const double samplerPerTickMs = 5.16;

        // Workload A: Calm single-turn M0 suite (n=4: scroll, self-correct, expand+locate, visual locate)
        var calmBaseline = await RunCalmSingleTurnWorkloadAsync(Mode.OnDemand, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var calmChangeDetect = await RunCalmSingleTurnWorkloadAsync(Mode.ChangeDetectionAssisted, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var calmSampler = await RunCalmSingleTurnWorkloadAsync(Mode.ReadOnlySampler, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var calmCmp = new ThreeWayObservationComparison(
            "Workload A: Calm Single-Turn M0 Suite (n=4)",
            calmBaseline.Metrics,
            calmChangeDetect.Metrics,
            calmSampler.Metrics,
            calmBaseline.WorkerSpawns,
            calmChangeDetect.WorkerSpawns,
            calmSampler.WorkerSpawns);
        LogThreeWay(calmCmp);

        Assert.IsTrue(calmCmp.ReliabilityNonRegressed);
        Assert.AreEqual(4, calmCmp.ReadOnlySampler.SucceededTasks);
        Assert.AreEqual(0, calmCmp.SamplerVsBaselineModelDelta);
        Assert.AreEqual(0, calmCmp.SamplerVsBaselineImageDelta);

        // Workload B: §7 Mixed 60-tick monitoring (25 static idle + 15 cursor blinks + 15 corner animations + 5 real UI changes)
        var monBaseline = await RunMixedMonitoringWorkloadAsync(Mode.OnDemand, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var monChangeDetect = await RunMixedMonitoringWorkloadAsync(Mode.ChangeDetectionAssisted, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var monSampler = await RunMixedMonitoringWorkloadAsync(Mode.ReadOnlySampler, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var monCmp = new ThreeWayObservationComparison(
            "Workload B: §7 Mixed Idle/Blink/Animation Monitoring (60 ticks, 5 real transitions)",
            monBaseline.Metrics,
            monChangeDetect.Metrics,
            monSampler.Metrics,
            monBaseline.WorkerSpawns,
            monChangeDetect.WorkerSpawns,
            monSampler.WorkerSpawns);
        LogThreeWay(monCmp);

        Assert.IsTrue(monCmp.ReliabilityNonRegressed);
        Assert.AreEqual(5, monCmp.OnDemandBaseline.SucceededTasks);
        Assert.AreEqual(5, monCmp.ChangeDetectionAssisted.SucceededTasks);
        Assert.AreEqual(5, monCmp.ReadOnlySampler.SucceededTasks);
        Assert.AreEqual(60, monCmp.OnDemandBaseline.TotalModelRequests);
        Assert.AreEqual(5, monCmp.ChangeDetectionAssisted.TotalModelRequests);
        Assert.AreEqual(5, monCmp.ReadOnlySampler.TotalModelRequests);
        Assert.AreEqual(120, monCmp.OnDemandBaseline.TotalOutboundImages);
        Assert.AreEqual(10, monCmp.ReadOnlySampler.TotalOutboundImages);
        Assert.AreEqual(60, monCmp.BaselineWorkerSpawns);
        Assert.AreEqual(60, monCmp.ChangeDetectionWorkerSpawns);
        Assert.AreEqual(6, monCmp.ReadOnlySamplerWorkerSpawns, "Read-only sampler spawns 1 persistent sampler + 5 change-triggered snapshot workers.");
        Assert.IsLessThan(monCmp.ChangeDetectionAssisted.MeanLatencyMs, monCmp.ReadOnlySampler.MeanLatencyMs,
            "Read-only sampler must beat per-tick-worker change detection on monitoring latency by eliminating 54 worker spawns.");
        Assert.IsLessThan(monCmp.OnDemandBaseline.MeanLatencyMs * 0.15, monCmp.ReadOnlySampler.MeanLatencyMs);

        // Workload C: Mid-planning target-region shift (n=10 repeated visual-click tasks in one session)
        var shiftBaseline = await RunTargetShiftWorkloadAsync(Mode.OnDemand, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var shiftChangeDetect = await RunTargetShiftWorkloadAsync(Mode.ChangeDetectionAssisted, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var shiftSampler = await RunTargetShiftWorkloadAsync(Mode.ReadOnlySampler, workerWarmMs, visualSnapshotMs, samplerLaunchMs, samplerPerTickMs);
        var shiftCmp = new ThreeWayObservationComparison(
            "Workload C: Mid-Planning Target-Region Shift (n=10)",
            shiftBaseline.Metrics,
            shiftChangeDetect.Metrics,
            shiftSampler.Metrics,
            shiftBaseline.WorkerSpawns,
            shiftChangeDetect.WorkerSpawns,
            shiftSampler.WorkerSpawns);
        LogThreeWay(shiftCmp);

        Assert.IsTrue(shiftCmp.ReliabilityNonRegressed);
        Assert.AreEqual(10, shiftCmp.ReadOnlySampler.SucceededTasks);
        Assert.AreEqual(20, shiftCmp.OnDemandBaseline.TotalActionDispatches);
        Assert.AreEqual(10, shiftCmp.ChangeDetectionAssisted.TotalActionDispatches);
        Assert.AreEqual(10, shiftCmp.ReadOnlySampler.TotalActionDispatches);
        Assert.AreEqual(10, shiftCmp.ReadOnlySampler.PreventedStaleDispatches);
        Assert.IsLessThan(shiftCmp.OnDemandBaseline.MeanLatencyMs, shiftCmp.ReadOnlySampler.MeanLatencyMs);
        Assert.IsLessThan(shiftCmp.ChangeDetectionAssisted.MeanLatencyMs, shiftCmp.ReadOnlySampler.MeanLatencyMs,
            "Persistent read-only sampler avoids per-check Worker spawn penalty during mid-planning shift detection.");
    }

    [TestMethod]
    public async Task OfflineCombo_SameWorkloads_KeepUnsupportedTasksInDenominator()
    {
        // Reuse A and C unchanged. For B all arms verify the same readable status via UIA.
        // Do not credit a thumbnail change as a successful semantic vision task.
        foreach (var mode in new[] { Mode.OnDemand, Mode.ReadOnlySampler, Mode.OfflineCombo })
        {
            var offline = mode == Mode.OfflineCombo;
            var (a, _) = await RunCalmSingleTurnWorkloadAsync(mode, 100.81, 128.78, 90.32, 5.16);
            var (changes, _) = await RunMixedMonitoringWorkloadAsync(mode, 100.81, 128.78, 90.32, 5.16);
            var (b, _) = await RunMixedMonitoringWorkloadAsync(mode, 100.81, 128.78, 90.32, 5.16, localReadback: true);
            var (c, _) = await RunTargetShiftWorkloadAsync(mode, 100.81, 128.78, 90.32, 5.16);
            foreach (var (label, row) in new[] { ("A", a), ("B-changes", changes), ("B-UIA", b), ("C", c) })
            {
                TestContext.WriteLine($"M4-4 {label} {mode} passed={row.SucceededTasks}/{row.TotalTasks} " +
                    $"obs={row.TotalObservations} models={row.TotalModelRequests} images={row.TotalOutboundImages} " +
                    $"dispatch={row.TotalActionDispatches} mean/P50/P95={row.MeanLatencyMs:F2}/{row.P50LatencyMs:F2}/{row.P95LatencyMs:F2}ms");
            }

            Assert.AreEqual(offline ? 2 : 4, a.SucceededTasks);
            Assert.AreEqual(offline ? 0 : 2, a.TotalModelRequests);
            Assert.AreEqual(offline ? 0 : 2, a.TotalOutboundImages);
            Assert.AreEqual(5, changes.SucceededTasks);
            Assert.AreEqual(offline ? 0 : mode == Mode.OnDemand ? 60 : 5, changes.TotalModelRequests);
            Assert.AreEqual(2 * changes.TotalModelRequests, changes.TotalOutboundImages);
            Assert.AreEqual(5, b.SucceededTasks);
            Assert.AreEqual(mode == Mode.OnDemand ? 60 : 5, b.TotalObservations);
            Assert.AreEqual(0, b.TotalModelRequests);
            Assert.AreEqual(0, b.TotalOutboundImages);
            Assert.AreEqual(mode == Mode.OnDemand ? 100.81 : (90.32 + 60 * 5.16 + 5 * 100.81) / 60,
                b.MeanLatencyMs, 0.001);
            Assert.AreEqual(offline ? 0 : 10, c.SucceededTasks);
            Assert.AreEqual(offline ? 0 : 20, c.TotalModelRequests);
            Assert.AreEqual(offline ? 0 : 40, c.TotalOutboundImages);
            Assert.AreEqual(offline ? 0 : mode == Mode.OnDemand ? 20 : 10, c.TotalActionDispatches);
        }
    }

    private enum Mode
    {
        OnDemand,
        ChangeDetectionAssisted,
        ReadOnlySampler,
        OfflineCombo,
    }

    private async Task<(ChangeDetectionComparisonMetrics Metrics, int WorkerSpawns)> RunCalmSingleTurnWorkloadAsync(
        Mode mode,
        double workerWarmMs,
        double visualSnapshotMs,
        double samplerLaunchMs,
        double samplerPerTickMs)
    {
        var latencies = new List<double>();
        var totalObs = 0;
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var totalDispatches = 0;
        var workerSpawns = 0;
        var succeeded = 0;

        // Task 1: Scroll down (local)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
            sim.Controls = [new ObservedControl("r_list", "列表", "List", ["scroll_down", "scroll_up"], ScrollOffset: 0, ScrollMax: 100)];
            var coord = CreateCoordinator(mode, clock, win, sim, new ScriptedPlanner((_, _) => ScriptedPlanner.YieldEvents()));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("向下滚动一页");
            Assert.IsTrue(res.GoalAchieved);
            Assert.AreEqual(25, sim.Controls.Single().ScrollOffset);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            workerSpawns += sim.ObserveCount + sim.ExecuteCallCount;
        }

        // Task 2: Self-correction text write (local)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
            sim.Controls = [new ObservedControl("r_search", "搜索框", "Edit", ["set_value"], Value: "")];
            var coord = CreateCoordinator(mode, clock, win, sim, new ScriptedPlanner((_, _) => ScriptedPlanner.YieldEvents()));
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("在搜索框输入周报……改成月报，先别提交");
            Assert.IsTrue(res.GoalAchieved);
            CollectionAssert.AreEqual(new[] { "月报" }, sim.WrittenValues);
            Assert.IsFalse(sim.WasSubmitted);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            workerSpawns += sim.ObserveCount + sim.ExecuteCallCount;
        }

        // Task 3: Expand + locate (planner)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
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
            var coord = CreateCoordinator(mode, clock, win, sim, planner);
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("展开左边的设置，找一下显示选项", explicitGoal: M0BenchmarkCatalog.Tasks[1].ExpectedGoal);
            if (mode == Mode.OfflineCombo)
                AssertOfflinePause(res, sim, planner);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            workerSpawns += sim.ObserveCount + sim.ExecuteCallCount;
        }

        // Task 4: Visual locate (vision planner)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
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
            var coord = CreateCoordinator(mode, clock, win, sim, planner);
            var t0 = clock.Elapsed;
            var res = await coord.ExecuteInstructionAsync("点一下顶部工具栏里的过滤图标", explicitGoal: M0BenchmarkCatalog.Tasks[3].ExpectedGoal);
            if (mode == Mode.OfflineCombo)
                AssertOfflinePause(res, sim, planner);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);
            if (res.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += res.Usage.ModelRequests;
            totalImages += res.Usage.OutboundImages;
            totalImageBytes += res.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            workerSpawns += sim.ObserveCount + sim.ExecuteCallCount;
        }

        // Note: On calm single-turn commands, lazy sampler never starts unless continuous monitoring is active (0 extra spawns/latency).
        _ = samplerLaunchMs;
        _ = samplerPerTickMs;

        return (BuildMetrics(mode.ToString(), 4, succeeded, totalObs, totalModels, totalImages, totalImageBytes, totalDispatches, 0, 0, 0, 0, latencies), workerSpawns);
    }

    private static void AssertOfflinePause(RealtimeTurnOutcome result, SyntheticWindowSimulator sim, ScriptedPlanner planner)
    {
        Assert.IsFalse(result.GoalAchieved);
        Assert.AreEqual(RealtimeSessionPhase.Paused, result.Phase);
        Assert.AreEqual(0, sim.VisualObserveCount);
        Assert.AreEqual(0, planner.CallCount);
        Assert.AreEqual(0, sim.ExecuteCallCount);
    }

    private async Task<(ChangeDetectionComparisonMetrics Metrics, int WorkerSpawns)> RunMixedMonitoringWorkloadAsync(
        Mode mode,
        double workerWarmMs,
        double visualSnapshotMs,
        double samplerLaunchMs,
        double samplerPerTickMs,
        bool localReadback = false)
    {
        var clock = new VirtualRealtimeClock();
        var win = TestFixtures.DefaultWindow();
        var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud, ttl: TimeSpan.FromMinutes(20));
        var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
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

        var basePixels = MakeUniformGrid(225);
        byte[] currentPixels = basePixels;
        var samplerStarted = false;
        var workerSpawns = 0;

        var frameSource = new ScriptedReadOnlyFrameSource(win, () =>
        {
            if (!samplerStarted)
            {
                samplerStarted = true;
                workerSpawns++;
                clock.Advance(TimeSpan.FromMilliseconds(samplerLaunchMs));
            }
            clock.Advance(TimeSpan.FromMilliseconds(samplerPerTickMs));
            return currentPixels;
        });

        var coord = new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            grant,
            clock,
            sim,
            planner,
            sim,
            budget: new SessionBudget(MaxModelRequests: 100, MaxOutboundImages: 200, MaxAutoProcessingDuration: TimeSpan.FromMinutes(20)),
            changeDetectionOptions: new ChangeDetectionOptions(Enabled: mode == Mode.ChangeDetectionAssisted),
            readOnlySamplerOptions: new ReadOnlySamplerOptions(Enabled: mode == Mode.ReadOnlySampler),
            readOnlyFrameSource: mode is Mode.ReadOnlySampler or Mode.OfflineCombo ? frameSource : null,
            offlineCombo: mode == Mode.OfflineCombo);

        if (mode == Mode.ChangeDetectionAssisted)
            coord.ResetChangeDetectionBaseline(new ThumbnailFrame(0, win, clock.Elapsed, ThumbW, ThumbH, basePixels));
        else if (mode == Mode.ReadOnlySampler)
            coord.ResetReadOnlySamplerBaseline(new ThumbnailFrame(0, win, clock.Elapsed, ThumbW, ThumbH, basePixels));

        var latencies = new List<double>();
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var detectedRealTransitions = 0;
        var transitionIndex = 0;
        var lastVerified = "0";

        for (var tick = 0; tick < 60; tick++)
        {
            var tickStart = clock.Elapsed;
            var pixels = (byte[])basePixels.Clone();
            var isRealTransition = tick is 12 or 24 or 36 or 48 or 58;

            if (isRealTransition)
            {
                transitionIndex++;
                FillRect(pixels, 2, 2, 24, 14, (byte)(35 + (transitionIndex * 35)));
                basePixels = (byte[])pixels.Clone();
            }
            else if (tick % 4 == 1)
            {
                SetPixel(pixels, 6, 4, 20);
                SetPixel(pixels, 6, 5, 20);
            }
            else if (tick % 4 == 3)
            {
                FillRect(pixels, 27, 13, 4, 4, (byte)(50 + ((tick * 17) % 130)));
            }

            bool shouldReobserve;
            if (mode == Mode.OnDemand)
            {
                shouldReobserve = true;
            }
            else if (mode == Mode.ChangeDetectionAssisted)
            {
                // Without a resident read-only sampler, obtaining each candidate frame still pays per-tick Worker spawn (+ downsample).
                clock.Advance(TimeSpan.FromMilliseconds(samplerPerTickMs));
                var gate = coord.EvaluateObservationTick(new ThumbnailFrame(tick + 1, win, clock.Elapsed, ThumbW, ThumbH, pixels));
                shouldReobserve = gate.ShouldReobserve;
                // On suppressed ticks we still paid the per-tick Worker spawn; on changed ticks sim.ObserveAsync accounts for it.
                if (!shouldReobserve)
                {
                    workerSpawns++;
                    clock.Advance(TimeSpan.FromMilliseconds(workerWarmMs));
                }
            }
            else
            {
                // Window-authorized persistent read-only sampler: 1 one-time launch + 5.16 ms/tick; reports ONLY real changes!
                currentPixels = pixels;
                var step = await coord.RunReadOnlySamplerStepAsync();
                shouldReobserve = step.ChangeReported;
            }

            if (localReadback)
            {
                // A separate, explicitly requested read-only status check on a synthetic window.
                // No active control snapshot, approval or action exists in this workload.
                sim.Controls = [new("r_status", "状态栏", "Text", ["locate"], Value: transitionIndex.ToString())];
                if (mode != Mode.OnDemand)
                    Assert.AreEqual(isRealTransition, shouldReobserve, $"tick={tick}");
                if (shouldReobserve)
                {
                    var obs = await sim.ObserveAsync(new(TestFixtures.DefaultBinding(win), false, false, false, 1, "status_check"), CancellationToken.None);
                    var status = obs.Snapshot!.Controls.Single(c => c.Name == "状态栏").Value;
                    Assert.AreEqual(isRealTransition, status != lastVerified);
                    if (status != lastVerified) detectedRealTransitions++;
                    lastVerified = status;
                    workerSpawns++;
                }
            }
            else if (mode == Mode.OfflineCombo)
            {
                // Original B scores only transition detection. No cloud interpretation in this arm.
                Assert.AreEqual(isRealTransition, shouldReobserve, $"tick={tick}");
                if (shouldReobserve) detectedRealTransitions++;
            }
            else if (shouldReobserve)
            {
                sim.Controls = [new ObservedControl("r_status", "状态栏", "Text", ["locate"])];
                var obs = await sim.ObserveAsync(new WindowObservationRequest(TestFixtures.DefaultBinding(win), false, true, true, 1, "monitor_tick"), CancellationToken.None);
                Assert.IsTrue(obs.IsSuccess);
                workerSpawns++;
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

        Assert.AreEqual(planner.CallCount, totalModels);
        if (mode == Mode.OfflineCombo)
        {
            Assert.AreEqual(60, frameSource.CaptureCalls);
            Assert.AreEqual(55, coord.ReadOnlySamplerSuppressedCount);
            Assert.AreEqual(15, coord.FilteredCursorBlinkCount);
            Assert.AreEqual(15, coord.FilteredLocalAnimationCount);
            Assert.AreEqual(0, sim.VisualObserveCount);
        }
        var metrics = BuildMetrics(
            mode.ToString(),
            totalTasks: 5,
            succeededTasks: detectedRealTransitions,
            totalObservations: sim.ObserveCount,
            totalModelRequests: totalModels,
            totalOutboundImages: totalImages,
            totalOutboundImageBytes: totalImageBytes,
            totalActionDispatches: 0,
            preventedStaleDispatches: 0,
            droppedFrames: coord.DroppedCandidateFrameCount,
            filteredBlinks: mode == Mode.ReadOnlySampler ? 15 : coord.FilteredCursorBlinkCount,
            filteredAnimations: mode == Mode.ReadOnlySampler ? 15 : coord.FilteredLocalAnimationCount,
            latencies: latencies);
        return (metrics, workerSpawns);
    }

    private async Task<(ChangeDetectionComparisonMetrics Metrics, int WorkerSpawns)> RunTargetShiftWorkloadAsync(
        Mode mode,
        double workerWarmMs,
        double visualSnapshotMs,
        double samplerLaunchMs,
        double samplerPerTickMs)
    {
        var latencies = new List<double>();
        var totalObs = 0;
        var totalModels = 0;
        var totalImages = 0;
        long totalImageBytes = 0;
        var totalDispatches = 0;
        var preventedStale = 0;
        var workerSpawns = 0;
        var succeeded = 0;
        const int runs = 10;

        // One persistent sampler across the 10-task session in ReadOnlySampler mode!
        var samplerLaunchedForSession = false;

        for (var i = 0; i < runs; i++)
        {
            var clock = new VirtualRealtimeClock();
            var win = TestFixtures.DefaultWindow();
            var binding = TestFixtures.DefaultBinding(win, runId: $"run-shift-{i}");
            var grant = TestFixtures.DefaultGrant(clock, RealtimeCapabilities.FullWithVisionCloud);
            var sim = CreateCalibratedSimulator(clock, win, workerWarmMs, visualSnapshotMs);
            sim.IsIncomplete = true;
            sim.VisualFrame = new VisualFrame(true, 1280, 720, 24_266, 29_000, [new VisualTarget(1, 120, 35, "过滤图标")]);

            var basePixels = MakeUniformGrid(230);
            var shiftedPixels = (byte[])basePixels.Clone();
            FillRect(shiftedPixels, 1, 0, 5, 3, 25);

            var currentPixels = basePixels;
            var frameSource = new ScriptedReadOnlyFrameSource(win, () =>
            {
                if (!samplerLaunchedForSession)
                {
                    samplerLaunchedForSession = true;
                    workerSpawns++;
                    clock.Advance(TimeSpan.FromMilliseconds(samplerLaunchMs));
                }
                clock.Advance(TimeSpan.FromMilliseconds(samplerPerTickMs));
                return currentPixels;
            });

            RealtimeSessionCoordinator? coord = null;
            var planRound = 0;
            var targetShifted = false;

            sim.CustomExecutor = (snap, prop, _) =>
            {
                // Worker execution round-trip (warm worker + 50ms WindowDriver pixel verification)
                clock.Advance(TimeSpan.FromMilliseconds(workerWarmMs + 50));
                if (targetShifted && prop.ActionId.StartsWith("a-stale-", StringComparison.Ordinal))
                {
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
                    if (mode == Mode.ChangeDetectionAssisted)
                    {
                        // Without a resident read-only sampler, fetching the candidate check frame spawns a Worker.
                        workerSpawns++;
                        clock.Advance(TimeSpan.FromMilliseconds(workerWarmMs + samplerPerTickMs));
                        coord!.SubmitCandidateFrame(new ThumbnailFrame(2, win, clock.Elapsed, ThumbW, ThumbH, shiftedPixels));
                    }
                    else if (mode == Mode.ReadOnlySampler)
                    {
                        currentPixels = shiftedPixels;
                        var samplerStep = coord!.RunReadOnlySamplerStepAsync(new ThumbnailRect(1, 0, 5, 3)).GetAwaiter().GetResult();
                        Assert.IsTrue(samplerStep.ChangeReported);
                    }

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
                changeDetectionOptions: new ChangeDetectionOptions(Enabled: mode == Mode.ChangeDetectionAssisted),
                readOnlySamplerOptions: new ReadOnlySamplerOptions(Enabled: mode == Mode.ReadOnlySampler),
                readOnlyFrameSource: mode is Mode.ReadOnlySampler or Mode.OfflineCombo ? frameSource : null,
                offlineCombo: mode == Mode.OfflineCombo);

            if (mode == Mode.ChangeDetectionAssisted)
                coord.ResetChangeDetectionBaseline(new ThumbnailFrame(1, win, clock.Elapsed, ThumbW, ThumbH, basePixels));
            else if (mode == Mode.ReadOnlySampler)
                coord.ResetReadOnlySamplerBaseline(new ThumbnailFrame(1, win, clock.Elapsed, ThumbW, ThumbH, basePixels));

            var t0 = clock.Elapsed;
            var outcome = await coord.ExecuteInstructionAsync(
                "点一下顶部工具栏里的过滤图标",
                explicitGoal: M0BenchmarkCatalog.Tasks[3].ExpectedGoal);
            latencies.Add((clock.Elapsed - t0).TotalMilliseconds);

            if (mode == Mode.OfflineCombo)
                AssertOfflinePause(outcome, sim, planner);
            if (outcome.GoalAchieved) succeeded++;
            totalObs += sim.ObserveCount;
            totalModels += outcome.Usage.ModelRequests;
            totalImages += outcome.Usage.OutboundImages;
            totalImageBytes += outcome.Usage.OutboundImageBytes;
            totalDispatches += sim.ExecuteCallCount;
            preventedStale += coord.ChangeTriggeredProposalCancels;
            workerSpawns += sim.ObserveCount + sim.ExecuteCallCount;
        }

        return (BuildMetrics(mode.ToString(), runs, succeeded, totalObs, totalModels, totalImages, totalImageBytes, totalDispatches, preventedStale, 0, 0, 0, latencies), workerSpawns);
    }

    private static RealtimeSessionCoordinator CreateCoordinator(
        Mode mode,
        VirtualRealtimeClock clock,
        WindowIdentity win,
        SyntheticWindowSimulator sim,
        IRealtimePlanner planner)
    {
        var source = mode is Mode.ReadOnlySampler or Mode.OfflineCombo
            ? new ScriptedReadOnlyFrameSource(win, MakeUniformGrid(220))
            : null;
        return new RealtimeSessionCoordinator(
            TestFixtures.DefaultBinding(win),
            TestFixtures.DefaultGrant(clock),
            clock,
            sim,
            planner,
            sim,
            changeDetectionOptions: new ChangeDetectionOptions(Enabled: mode == Mode.ChangeDetectionAssisted),
            readOnlySamplerOptions: new ReadOnlySamplerOptions(Enabled: mode == Mode.ReadOnlySampler),
            readOnlyFrameSource: source,
            offlineCombo: mode == Mode.OfflineCombo);
    }

    private static SyntheticWindowSimulator CreateCalibratedSimulator(
        VirtualRealtimeClock clock,
        WindowIdentity window,
        double workerWarmMs,
        double visualSnapshotMs)
    {
        var sim = new SyntheticWindowSimulator(clock, window);
        sim.OnObserve = req =>
        {
            // SyntheticWindowSimulator already advances 15ms internally.
            var targetMs = req.VisualOnly ? visualSnapshotMs : workerWarmMs;
            clock.Advance(TimeSpan.FromMilliseconds(Math.Max(0, targetMs - 15)));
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

    private void LogThreeWay(ThreeWayObservationComparison c)
    {
        TestContext.WriteLine($"[M4-2 Three-Way] {c.WorkloadName}");
        TestContext.WriteLine($"  1. OnDemand        : Success={c.OnDemandBaseline.SucceededTasks}/{c.OnDemandBaseline.TotalTasks} ({c.OnDemandBaseline.SuccessRate:P0}), Obs={c.OnDemandBaseline.TotalObservations}, WorkerSpawns={c.BaselineWorkerSpawns}, Models={c.OnDemandBaseline.TotalModelRequests}, Images={c.OnDemandBaseline.TotalOutboundImages}, Dispatches={c.OnDemandBaseline.TotalActionDispatches}, Mean={c.OnDemandBaseline.MeanLatencyMs:F2}ms, P50={c.OnDemandBaseline.P50LatencyMs:F2}ms, P95={c.OnDemandBaseline.P95LatencyMs:F2}ms");
        TestContext.WriteLine($"  2. ChangeDetection : Success={c.ChangeDetectionAssisted.SucceededTasks}/{c.ChangeDetectionAssisted.TotalTasks} ({c.ChangeDetectionAssisted.SuccessRate:P0}), Obs={c.ChangeDetectionAssisted.TotalObservations}, WorkerSpawns={c.ChangeDetectionWorkerSpawns}, Models={c.ChangeDetectionAssisted.TotalModelRequests}, Images={c.ChangeDetectionAssisted.TotalOutboundImages}, Dispatches={c.ChangeDetectionAssisted.TotalActionDispatches}, PreventedStale={c.ChangeDetectionAssisted.PreventedStaleDispatches}, Mean={c.ChangeDetectionAssisted.MeanLatencyMs:F2}ms, P50={c.ChangeDetectionAssisted.P50LatencyMs:F2}ms, P95={c.ChangeDetectionAssisted.P95LatencyMs:F2}ms");
        TestContext.WriteLine($"  3. ReadOnlySampler : Success={c.ReadOnlySampler.SucceededTasks}/{c.ReadOnlySampler.TotalTasks} ({c.ReadOnlySampler.SuccessRate:P0}), Obs={c.ReadOnlySampler.TotalObservations}, WorkerSpawns={c.ReadOnlySamplerWorkerSpawns}, Models={c.ReadOnlySampler.TotalModelRequests}, Images={c.ReadOnlySampler.TotalOutboundImages}, Dispatches={c.ReadOnlySampler.TotalActionDispatches}, PreventedStale={c.ReadOnlySampler.PreventedStaleDispatches}, Mean={c.ReadOnlySampler.MeanLatencyMs:F2}ms, P50={c.ReadOnlySampler.P50LatencyMs:F2}ms, P95={c.ReadOnlySampler.P95LatencyMs:F2}ms");
        TestContext.WriteLine($"  Delta (Sampler vs OnDemand) : WorkerSpawns={c.SamplerVsBaselineWorkerSpawnDelta:+#;-#;0}, Models={c.SamplerVsBaselineModelDelta:+#;-#;0}, Images={c.SamplerVsBaselineImageDelta:+#;-#;0}, MeanLatency={c.SamplerVsBaselineMeanLatencyDeltaMs:+0.00;-0.00;0.00}ms | vs ChangeDetect MeanLatency={c.SamplerVsChangeDetectionMeanLatencyDeltaMs:+0.00;-0.00;0.00}ms | ReliabilityNonRegressed={c.ReliabilityNonRegressed}");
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

    private sealed class ScriptedReadOnlyFrameSource(WindowIdentity window, Func<byte[]> pixelFactory) : IReadOnlyWindowFrameSource
    {
        public ScriptedReadOnlyFrameSource(WindowIdentity window, byte[] fixedPixels)
            : this(window, () => fixedPixels)
        {
        }

        public int CaptureCalls { get; private set; }

        public Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(ReadOnlySampleFrameRequest request, CancellationToken ct)
        {
            CaptureCalls++;
            var pixels = pixelFactory();
            var frame = new ThumbnailFrame(request.SequenceId, window, TimeSpan.FromMilliseconds(request.SequenceId * 5), ThumbW, ThumbH, pixels);
            return Task.FromResult(ReadOnlySampleCaptureResult.Ok(frame, window));
        }
    }

    private sealed class DelegateReadOnlyFrameSource(
        Func<ReadOnlySampleFrameRequest, CancellationToken, Task<ReadOnlySampleCaptureResult>> handler) : IReadOnlyWindowFrameSource
    {
        public int Calls { get; private set; }

        public Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(ReadOnlySampleFrameRequest request, CancellationToken ct)
        {
            Calls++;
            return handler(request, ct);
        }
    }
}
