using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPipelinePolicyTests;

[TestClass]
[TestCategory("Component.PuddingPipelinePolicy")]
public sealed class PipelineL1GateTests
{
    private static readonly PipelineL1CheckRequirement Build = new() { CheckId = "build", Command = "dotnet build" };
    private static readonly PipelineL1CheckResult Green = new() { CheckId = "build", Passed = true, ExitCode = 0 };

    private static PipelineVerificationOutcome Decide(PipelineL1CheckRequirement[] expected, PipelineL1CheckResult[] reports,
        bool requireL1 = true, bool l2 = true) => PipelineCompletionGateEvaluator.Evaluate(new()
        {
            ExpectedL1Checks = expected,
            L1Results = reports,
            L2Verdict = new() { Decision = PipelineVerificationDecision.Handoff },
            Policy = new() { RequireL1Pass = requireL1, RequireL2Checker = l2 }
        });

    private static void Blocked(PipelineVerificationOutcome outcome)
    {
        Assert.AreEqual(PipelineVerificationDecision.Continue, outcome.FinalDecision);
        Assert.AreEqual("l1_required_checks_failed", outcome.ReasonCode);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Running, outcome.NextNodeStatus);
    }

    [TestMethod]
    public void EmptyOrOptionalOnlyManifest_BlocksEvenWithoutL2()
    {
        Blocked(Decide([], []));
        Blocked(Decide([], [], l2: false));
        Blocked(Decide([Build with { Required = false }], [Green with { Required = false }]));
    }

    [TestMethod]
    public void MissingReport_CannotBeReplacedByDuplicateOrOtherCheck()
    {
        PipelineL1CheckRequirement[] checks = [Build, Build with { CheckId = "review" }];
        Blocked(Decide(checks, [Green]));
        Blocked(Decide(checks, [Green, Green]));
        Blocked(Decide(checks, [Green, Green with { CheckId = "other" }]));
        Blocked(Decide([Build, Build], [Green]));
        Blocked(Decide([Build], [Green, Green]));
        Blocked(Decide([Build], [Green with { Kind = PipelineL1CheckKind.GitCleanWorktree }]));
        Blocked(Decide([Build], [Green with { Required = false }]));
        Blocked(Decide([Build], [Green with { Passed = false }], requireL1: false));
    }

    [TestMethod]
    public void UnsupportedOrIncompleteCheck_CannotClaimSuccess()
    {
        Blocked(Decide([Build with { Kind = (PipelineL1CheckKind)99 }], [Green with { Kind = (PipelineL1CheckKind)99 }]));
        Blocked(Decide([Build with { Command = " " }], [Green]));
        Blocked(Decide([Build], [Green with { ExitCode = null }]));
        Blocked(Decide([Build], [Green with { ExitCode = 1 }]));
        Blocked(Decide([Build with { Command = "dotnet test --filter Missing" }], [Green]));
        Blocked(Decide([Build with { Command = "run.cmd --logger trx" }], [Green]));
        Blocked(Decide([Build], [Green with { Trx = new(0, 0, 0, 0, []) }]));
    }

    [TestMethod]
    public void Trx_RequiresExecutionAndEveryTarget()
    {
        var test = Build with { Command = "dotnet test", TrxPath = "run.trx", RequiredTests = ["A", "B"] };
        var trx = new PipelineTrxEvidence(3, 3, 0, 1, ["A", "B"]);
        Blocked(Decide([test], [Green]));
        Blocked(Decide([test], [Green with { Trx = new(0, 0, 0, 0, []) }]));
        Blocked(Decide([test], [Green with { Trx = trx with { PassedTargets = ["A", "C"] } }]));
        Blocked(Decide([test], [Green with { Trx = trx with { Failed = 1 } }]));
        Assert.AreEqual(PipelineVerificationDecision.Handoff, Decide([test], [Green with { Trx = trx }]).FinalDecision);
    }

    [TestMethod]
    [DataRow("synthetic", "real_device", "device-1", false)]
    [DataRow("pending", "real_device", "device-1", false)]
    [DataRow("real_device", "real_device", null, false)]
    [DataRow(null, "real_device", null, false)]
    [DataRow("pending", null, null, false)]
    [DataRow("unknown", null, null, false)]
    [DataRow("synthetic", "synthetic", null, true)]
    [DataRow("real_device", "real_device", "device-1", true)]
    public void EvidenceSource_MustMatchRequirement(string? actual, string? required, string? run, bool pass)
    {
        var outcome = Decide([Build with { RequiredEvidence = required }],
            [Green with { EvidenceSource = actual, DeviceRunId = run }]);
        if (pass) Assert.AreEqual(PipelineVerificationDecision.Handoff, outcome.FinalDecision);
        else Blocked(outcome);
    }

    [TestMethod]
    public void ValidReports_IndependentOfOrderAndOptionalFailures()
    {
        var outcome = Decide([Build, Build with { CheckId = "lint" }, Build with { CheckId = "optional", Required = false }],
            [Green with { CheckId = "optional", Required = false, Passed = false }, Green with { CheckId = "lint" }, Green], l2: false);
        Assert.AreEqual(PipelineVerificationDecision.Handoff, outcome.FinalDecision);
        Assert.AreEqual(PipelineVerificationDecision.Handoff, Decide([], [], requireL1: false).FinalDecision);
    }

    [TestMethod]
    public void UnknownL2Decision_CannotBypassL1()
    {
        var outcome = PipelineCompletionGateEvaluator.Evaluate(new()
        {
            L2Verdict = new() { Decision = (PipelineVerificationDecision)100 }
        });
        Assert.AreEqual(PipelineVerificationDecision.NeedHuman, outcome.FinalDecision);
    }
}
