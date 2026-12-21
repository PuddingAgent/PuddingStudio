using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPipelinePolicyTests;

[TestClass]
[TestCategory("Component.PuddingPipelinePolicy")]
[TestCategory("Domain.Governance")]
public sealed class PipelineCompletionGateEvaluatorTests
{
    [TestMethod]
    public void SubAgentAsksQuestion_L2ReturnsNeedHuman_PausesInAwaitingHumanInputNeverCompleted()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            ExpectedL1Checks = [new() { CheckId = "diff", Kind = PipelineL1CheckKind.GitDiffNonEmpty }],
            L1Results = [new PipelineL1CheckResult { CheckId = "diff", Kind = PipelineL1CheckKind.GitDiffNonEmpty, Passed = false }],
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.NeedHuman,
                ReasonCode = "subagent_asked_clarifying_question",
                Summary = "子代理询问是否保留旧接口兼容层，尚未改代码。",
                QuestionForHuman = "是否需要保留旧接口兼容层？",
                ParseSucceeded = true
            },
            Policy = new PipelineCompletionGatePolicy
            {
                ApprovalGateMode = PipelineApprovalGateMode.Auto,
                RequireL1Pass = true,
                RequireL2Checker = true
            }
        });

        Assert.AreEqual(PipelineVerificationDecision.NeedHuman, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, outcome.NextNodeStatus);
        Assert.IsFalse(outcome.ShouldContinueLoop);
        Assert.AreEqual("是否需要保留旧接口兼容层？", outcome.QuestionForHuman);
    }

    [TestMethod]
    public void L1RequiredCheckFails_EvenIfL2SaysHandoff_DowngradesToContinue()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            ExpectedL1Checks = [new() { CheckId = "dotnet-test", Command = "test.cmd" }],
            L1Results =
            [
                new PipelineL1CheckResult
                {
                    CheckId = "dotnet-test",
                    Kind = PipelineL1CheckKind.CommandExitZero,
                    Required = true,
                    Passed = false,
                    ExitCode = 1,
                    Summary = "2 tests failed"
                }
            ],
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.Handoff,
                ReasonCode = "goal_satisfied",
                Summary = "looks done",
                ParseSucceeded = true
            },
            Policy = new PipelineCompletionGatePolicy
            {
                MaxVerificationLoops = 3,
                RequireL1Pass = true,
                RequireL2Checker = true
            }
        });

        Assert.AreEqual(PipelineVerificationDecision.Continue, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Running, outcome.NextNodeStatus);
        Assert.IsTrue(outcome.ShouldContinueLoop);
        Assert.IsTrue(outcome.WasDowngraded);
        StringAssert.Contains(outcome.FeedbackToSubAgent, "dotnet-test");
    }

    [TestMethod]
    public void InvalidL2Verdict_FailsClosedToNeedHumanNeverHandoff()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            ExpectedL1Checks = [new() { CheckId = "build", Command = "dotnet build" }],
            L1Results = [new PipelineL1CheckResult { CheckId = "build", Passed = true, ExitCode = 0 }],
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.Handoff,
                ParseSucceeded = false
            },
            Policy = new PipelineCompletionGatePolicy { RequireL2Checker = true }
        });

        Assert.AreEqual(PipelineVerificationDecision.NeedHuman, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, outcome.NextNodeStatus);
        Assert.AreEqual("checker_verdict_invalid", outcome.ReasonCode);
        Assert.IsTrue(outcome.WasDowngraded);
    }

    [TestMethod]
    public void ContinueLoop_AtMaxLoops_TriggersExhaustionBehavior()
    {
        var abortOutcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 3,
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.Continue,
                Summary = "still failing",
                ParseSucceeded = true
            },
            Policy = new PipelineCompletionGatePolicy
            {
                MaxVerificationLoops = 3,
                ExhaustionBehavior = PipelineExhaustionBehavior.Abort
            }
        });

        Assert.AreEqual(PipelineVerificationDecision.Abort, abortOutcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, abortOutcome.NextNodeStatus);
        Assert.AreEqual("verification_loop_limit_reached", abortOutcome.ReasonCode);
        Assert.IsFalse(abortOutcome.ShouldContinueLoop);
    }

    [TestMethod]
    public void ContinueLoop_SameEvidenceFingerprint_TriggersNoProgressBreaker()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 2,
            ConsecutiveNoProgressCount = 1,
            PreviousEvidenceFingerprint = "sha256:same",
            CurrentEvidenceFingerprint = "sha256:same",
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.Continue,
                Summary = "same failure again",
                ParseSucceeded = true
            },
            Policy = new PipelineCompletionGatePolicy
            {
                MaxVerificationLoops = 5,
                NoProgressThreshold = 2
            }
        });

        Assert.AreEqual(PipelineVerificationDecision.NeedHuman, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, outcome.NextNodeStatus);
        Assert.AreEqual("verification_no_progress_breaker", outcome.ReasonCode);
        Assert.AreEqual(2, outcome.NextConsecutiveNoProgressCount);
    }

    [TestMethod]
    public void HandoffPassed_RespectsApprovalGateModes()
    {
        var autoOutcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            ExpectedL1Checks = [new() { CheckId = "build", Command = "dotnet build" }],
            L1Results = [new PipelineL1CheckResult { CheckId = "build", Passed = true, ExitCode = 0 }],
            L2Verdict = new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true },
            Policy = new PipelineCompletionGatePolicy { ApprovalGateMode = PipelineApprovalGateMode.Auto }
        });
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, autoOutcome.NextNodeStatus);

        var approvalOutcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            ExpectedL1Checks = [new() { CheckId = "build", Command = "dotnet build" }],
            L1Results = [new PipelineL1CheckResult { CheckId = "build", Passed = true, ExitCode = 0 }],
            L2Verdict = new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true },
            Policy = new PipelineCompletionGatePolicy { ApprovalGateMode = PipelineApprovalGateMode.ApproveBeforeHandoff }
        });
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval, approvalOutcome.NextNodeStatus);
    }

    [TestMethod]
    public void BudgetExhausted_AlwaysStopsEvenIfL2SaysHandoff()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            BudgetExhausted = true,
            L2Verdict = new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true },
            Policy = new PipelineCompletionGatePolicy { ExhaustionBehavior = PipelineExhaustionBehavior.Abort }
        });

        Assert.AreEqual(PipelineVerificationDecision.Abort, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, outcome.NextNodeStatus);
        Assert.AreEqual("verification_budget_exhausted", outcome.ReasonCode);
    }

    [TestMethod]
    public void DeferVerdict_ClampsDeferSecondsIntoSafeWindow()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
        {
            LoopIndex = 1,
            L2Verdict = new PipelineL2CheckerVerdict
            {
                Decision = PipelineVerificationDecision.Defer,
                DeferSeconds = 5,
                ParseSucceeded = true
            },
            Policy = new PipelineCompletionGatePolicy { RequireL1Pass = false }
        });

        Assert.AreEqual(PipelineVerificationDecision.Defer, outcome.FinalDecision);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Deferred, outcome.NextNodeStatus);
        Assert.AreEqual(PipelineCompletionGateEvaluator.MinDeferSeconds, outcome.DeferSeconds);
    }

    [TestMethod]
    public void ComputeRollbackPlan_ResetsTargetAndDownstreamOnly()
    {
        var nodes = new[] { "collect", "fix", "test", "review", "commit", "side-doc" };
        var edges = new[]
        {
            new PipelineEdgeRef("collect", "fix"),
            new PipelineEdgeRef("fix", "test"),
            new PipelineEdgeRef("test", "review"),
            new PipelineEdgeRef("review", "commit"),
            new PipelineEdgeRef("collect", "side-doc")
        };

        var plan = PipelineCompletionGateEvaluator.ComputeRollbackPlan(nodes, edges, "test");

        CollectionAssert.AreEqual(new[] { "test", "review", "commit" }, plan.ResetNodeIds.ToArray());
        CollectionAssert.AreEquivalent(new[] { "collect", "fix", "side-doc" }, plan.PreservedNodeIds.ToArray());
    }
}
