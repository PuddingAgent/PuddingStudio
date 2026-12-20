using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// First development deliverable (设计方案 §6 首个开发任务):
/// Deterministic replay of "周报改月报" covering all 4 mandatory timing sequences and proving
/// "at-most-once write" on the simulated executor before touching any real window.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRealtimeAgent")]
[TestCategory("Domain.Foundation")]
public sealed class WeeklyToMonthlyTimingReplayTests
{
    private static (VirtualRealtimeClock Clock, SyntheticWindowSimulator Window, SessionBinding Binding, CapabilityGrant Grant)
        CreateSearchFixture()
    {
        var clock = new VirtualRealtimeClock();
        var winId = TestFixtures.DefaultWindow();
        var window = new SyntheticWindowSimulator(clock, winId)
        {
            Controls =
            [
                new ObservedControl("r1", "搜索框", "Edit", ["set_value", "focus"], State: "ready", Value: ""),
                new ObservedControl("r2", "搜索", "Button", ["invoke"], State: "ready"),
            ],
        };
        return (clock, window, TestFixtures.DefaultBinding(winId), TestFixtures.DefaultGrant(clock));
    }

    /// <summary>
    /// 时序 1（转写替换）：
    /// 说话期间先识别“在搜索框输入周报”（含单句 IsFinal），同句/后续替换为“改成月报，先别提交”。
    /// 增量阶段仅允许只读预热，绝不写入“周报”；仅在 Completed 定稿后写入一次“月报”，且未触发提交。
    /// </summary>
    [TestMethod]
    public async Task Sequence1_TranscriptReplacement_WritesMonthlyAtMostOnce_NeverWeekly_NoSubmit()
    {
        var (clock, window, binding, grant) = CreateSearchFixture();
        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, window, planner, window);

        var speech = TestFixtures.ToAsyncSpeech(
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 1, Text: "在搜索框输入周报", IsFinal: false, AudioSecondsDelta: 0.8),
            // Single-sentence IsFinal MUST NOT trigger any write side effect.
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 1, Text: "在搜索框输入周报", IsFinal: true, AudioSecondsDelta: 0.4),
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 2, Text: "……改成月报，先别提交", IsFinal: false, AudioSecondsDelta: 0.7),
            new SpeechStreamEvent(SpeechEventKind.TranscriptDelta, SentenceId: 2, Text: "……改成月报，先别提交", IsFinal: true, AudioSecondsDelta: 0.3),
            new SpeechStreamEvent(SpeechEventKind.Completed, Text: "在搜索框输入周报……改成月报，先别提交", AudioSecondsDelta: 0.1));

        var outcome = await coordinator.RunSpeechTurnAsync(speech, allowReadOnlyWarmup: true);

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase);
        Assert.IsTrue(outcome.GoalAchieved, outcome.Message);
        Assert.IsTrue(outcome.UsedLocalRuleOnly, "Unambiguous single search-box write should not invoke planner model.");
        Assert.AreEqual(0, planner.CallCount);
        Assert.AreEqual(1, window.ExecuteCallCount, "Mock executor must prove at-most-once write.");
        CollectionAssert.AreEqual(new[] { "月报" }, window.WrittenValues);
        Assert.DoesNotContain("周报", window.WrittenValues, "Intermediate transcript '周报' must never be written.");
        Assert.IsFalse(window.WasSubmitted, "ForbidSubmit ('先别提交') must not invoke submit button.");
        Assert.AreEqual("月报", window.Controls.Single(c => c.Ref == "r1").Value);
        Assert.IsGreaterThan(0.0, outcome.Usage.SpeechSeconds);
    }

    /// <summary>
    /// 时序 2（控制快照失效）：
    /// 模型推理超过 45 秒使首个控制快照过期；协调器必须丢弃旧快照提议、重新取样新控制快照后仅写入一次“月报”。
    /// </summary>
    [TestMethod]
    public async Task Sequence2_ControlSnapshotExpired_DiscardsStaleProposal_ReobservesAndWritesOnce()
    {
        var (clock, window, binding, grant) = CreateSearchFixture();
        var planAttempt = 0;

        var streamingPlanner = new ScriptedPlanner((req, ct) => PlanWithExpiryAsync(req, clock, () => ++planAttempt, ct));
        var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, window, streamingPlanner, window);

        var outcome = await coordinator.ExecuteInstructionAsync(
            "请帮我处理一下表单，把月报放到搜索框里，先别提交",
            explicitGoal: new GoalExpectation(IntentGoalKind.SetText, "搜索框", ExpectedValue: "月报", ForbidSubmit: true, ForbiddenWrittenValue: "周报"));

        Assert.AreEqual(RealtimeSessionPhase.Completed, outcome.Phase, outcome.Message);
        Assert.IsTrue(outcome.GoalAchieved);
        Assert.AreEqual(2, streamingPlanner.CallCount, "First attempt expired snapshot; second attempt re-planned on fresh snapshot.");
        Assert.AreEqual(1, window.ExecuteCallCount, "Expired snapshot proposal must never be dispatched; executor writes exactly once.");
        CollectionAssert.AreEqual(new[] { "月报" }, window.WrittenValues);
        Assert.AreNotEqual(
            streamingPlanner.Requests[0].Snapshot.SnapshotId,
            streamingPlanner.Requests[1].Snapshot.SnapshotId,
            "Second planning attempt must use a fresh control snapshot.");
        Assert.AreEqual(streamingPlanner.Requests[1].Snapshot.SnapshotId, window.ExecutedProposals[0].SnapshotId);
    }

    /// <summary>
    /// 时序 3（模型晚到）：
    /// v1 规划仍延迟返回写入“周报”的旧提议，同时用户已改口推进到 v2 要求写入“月报”。
    /// v1 晚到提议必须被丢弃且 0 派发，仅 v2 的“月报”被写入一次。
    /// </summary>
    [TestMethod]
    public async Task Sequence3_LateModelResponse_OldVersionProposalIsDropped_OnlyLatestMonthlyWrittenOnce()
    {
        var (clock, window, binding, grant) = CreateSearchFixture();
        var v1EnteredPlanner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLateV1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var planner = new ScriptedPlanner((req, ct) =>
        {
            if (req.IntentVersion == 1)
                return EmitLateStaleWeeklyAsync(req, v1EnteredPlanner, releaseLateV1);

            return ScriptedPlanner.YieldEvents(
                new PlannerStreamEvent(
                    PlannerStreamEventKind.Proposal,
                    Proposal: new ActionProposal(
                        req.IntentVersion,
                        "act-v2-monthly",
                        req.Snapshot.SnapshotId,
                        "set_value",
                        ElementRef: "r1",
                        Text: "月报",
                        Expected: new GoalExpectation(IntentGoalKind.SetText, "搜索框", ExpectedValue: "月报", ForbidSubmit: true, ForbiddenWrittenValue: "周报"),
                        IsComplete: true)));
        });

        var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, window, planner, window);

        // Start v1 turn (planning "周报"), wait until it is inside planner.
        var v1Task = coordinator.ExecuteInstructionAsync("请把周报放到搜索栏里，先别提交");
        await v1EnteredPlanner.Task;

        // User corrects mid-flight -> interrupts v1 and advances version.
        await coordinator.InterruptAsync(InterruptReason.UserVoiceCorrection);
        // Release v1's late model response ("周报") AFTER interruption.
        releaseLateV1.TrySetResult();
        var v1Outcome = await v1Task;

        Assert.AreEqual(RealtimeSessionPhase.Paused, v1Outcome.Phase);
        Assert.AreEqual(FailureClassification.UserInterrupted, v1Outcome.Failure);
        Assert.AreEqual(0, window.ExecuteCallCount, "Late v1 model response must produce 0 dispatches.");

        // Also test direct late commit attempt against serial gate with stale IntentVersion=1.
        var freshSnap = (await window.ObserveAsync(new WindowObservationRequest(binding, true, false, false, 1, "test"), CancellationToken.None)).Snapshot!;
        var lateCommit = await coordinator.TryCommitAndExecuteAsync(
            freshSnap,
            new ActionProposal(1, "late-v1-action", freshSnap.SnapshotId, "set_value", ElementRef: "r1", Text: "周报"),
            expectedIntentVersion: 1,
            CancellationToken.None);
        Assert.IsTrue(lateCommit.RejectedDueToInterruptOrVersion, "Serial gate must reject stale IntentVersion.");
        Assert.AreEqual(0, window.ExecuteCallCount);

        // Resume and run v2 ("月报").
        Assert.IsTrue(await coordinator.ResumeAfterPauseAsync());
        var v2Outcome = await coordinator.ExecuteInstructionAsync(
            "请把月报放到搜索栏里，先别提交",
            explicitGoal: new GoalExpectation(IntentGoalKind.SetText, "搜索框", ExpectedValue: "月报", ForbidSubmit: true, ForbiddenWrittenValue: "周报"));

        Assert.AreEqual(RealtimeSessionPhase.Completed, v2Outcome.Phase);
        Assert.IsTrue(v2Outcome.GoalAchieved);
        Assert.AreEqual(1, window.ExecuteCallCount, "Across v1 late response + v2 correction, executor writes at most once.");
        CollectionAssert.AreEqual(new[] { "月报" }, window.WrittenValues);
        Assert.DoesNotContain("周报", window.WrittenValues);
    }

    /// <summary>
    /// 时序 4（写入后丢失回执）：
    /// 写入“月报”提交给模拟执行器后回执丢失（worker_lost / Unknown）。
    /// 必须标为效果待核对（PendingVerification），停止自动操作，提供“查看当前窗口”和“结束”，
    /// 禁止自动重放；相同 ActionId 重复提交也只返回原记录，严格证明最多写入一次。
    /// </summary>
    [TestMethod]
    public async Task Sequence4_ReceiptLostAfterWrite_MarksPendingVerification_ForbidsReplay_AtMostOnceWrite()
    {
        var (clock, window, binding, grant) = CreateSearchFixture();
        window.CustomExecutor = (snap, proposal, ct) =>
        {
            // Simulate write actually reaching the UI, then worker pipe disconnects before receipt returns.
            var ctrlIdx = window.Controls.FindIndex(c => c.Ref == proposal.ElementRef);
            window.Controls[ctrlIdx] = window.Controls[ctrlIdx] with { Value = proposal.Text };
            return Task.FromResult(new ActionExecutionReceipt(
                proposal.ActionId,
                ActionExecutionCompletion.Unknown,
                ErrorCode: "worker_lost_after_submission",
                HasSideEffect: true,
                ObservedChange: false,
                Message: "回执丢失",
                ReceiptLost: true));
        };

        var planner = new ScriptedPlanner();
        var coordinator = new RealtimeSessionCoordinator(binding, grant, clock, window, planner, window);

        var outcome = await coordinator.ExecuteInstructionAsync("在搜索框输入周报……改成月报，先别提交");

        Assert.AreEqual(RealtimeSessionPhase.PendingVerification, outcome.Phase);
        Assert.IsFalse(outcome.GoalAchieved, "Lost receipt must never be falsely reported as verified success.");
        Assert.AreEqual(FailureClassification.EffectUncertain, outcome.Failure);
        Assert.HasCount(1, outcome.PendingVerificationActionIds);
        CollectionAssert.Contains(outcome.SuggestedNextActions.ToArray(), "查看当前窗口");
        CollectionAssert.Contains(outcome.SuggestedNextActions.ToArray(), "结束");
        Assert.AreEqual(1, window.ExecuteCallCount, "Must not replay after lost receipt.");
        CollectionAssert.AreEqual(new[] { "月报" }, window.WrittenValues);

        // Even if caller replays the exact same ActionId directly through the serial gate, it must return original record without re-executing.
        var committed = outcome.CommittedActions[0];
        var snap = M0BenchmarkCatalog.CreateSearchWindowSnapshot("s-replay", binding.Window, clock.UtcNow, TimeSpan.FromSeconds(45));
        var replay = await coordinator.TryCommitAndExecuteAsync(
            snap,
            new ActionProposal(committed.IntentVersion, committed.ActionId, snap.SnapshotId, "set_value", ElementRef: "r1", Text: "月报"),
            committed.IntentVersion,
            CancellationToken.None);

        Assert.IsTrue(replay.WasIdempotentReplay, "Duplicate ActionId must only read the original result.");
        Assert.AreEqual(committed.ActionId, replay.Record!.ActionId);
        Assert.AreEqual(1, window.ExecuteCallCount, "Executor write count must remain strictly 1.");

        // ResumeAfterPause must also refuse to auto-resume while PendingVerification is unresolved.
        Assert.IsFalse(await coordinator.ResumeAfterPauseAsync());
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> PlanWithExpiryAsync(
        PlannerRequest req,
        VirtualRealtimeClock clock,
        Func<int> nextAttempt,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var attempt = nextAttempt();
        await Task.Yield();
        if (attempt == 1)
            clock.Advance(TimeSpan.FromSeconds(46));
        else
            clock.Advance(TimeSpan.FromMilliseconds(120));

        ct.ThrowIfCancellationRequested();
        yield return new PlannerStreamEvent(PlannerStreamEventKind.Progress, ProgressText: $"attempt-{attempt}");
        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(
                req.IntentVersion,
                $"act-attempt-{attempt}",
                req.Snapshot.SnapshotId,
                "set_value",
                ElementRef: "r1",
                Text: "月报",
                Expected: req.ExpectedGoal,
                IsComplete: true,
                Source: "planner"));
        yield return new PlannerStreamEvent(PlannerStreamEventKind.Completed);
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> EmitLateStaleWeeklyAsync(
        PlannerRequest req,
        TaskCompletionSource entered,
        TaskCompletionSource release)
    {
        entered.TrySetResult();
        await release.Task;
        yield return new PlannerStreamEvent(
            PlannerStreamEventKind.Proposal,
            Proposal: new ActionProposal(
                req.IntentVersion,
                "act-v1-weekly-late",
                req.Snapshot.SnapshotId,
                "set_value",
                ElementRef: "r1",
                Text: "周报",
                IsComplete: true),
            IntentVersion: req.IntentVersion);
    }
}
