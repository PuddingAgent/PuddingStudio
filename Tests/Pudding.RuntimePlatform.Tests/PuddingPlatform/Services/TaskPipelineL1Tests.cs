using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    private async Task<PipelineL1CheckResult> RunCheck(PipelineL1CheckSpec check, string? reply = null)
    {
        var node = Node("verify", "subAgent") with { CompletionGate = new() { L1Checks = [check] } };
        var reports = await ApprovedHostService().RunL1ChecksAsync(
            new() { RunId = "run", WorkspaceId = "default", GraphId = "graph", RevisionId = "v1" }, node,
            new WorkspaceIsolationLease { LeaseId = "lease", RunId = "run", NodeId = "verify", WorkingDirectoryPath = _tempDir },
            new WorkspaceIsolationSnapshot { LeaseId = "lease", EvidenceFingerprint = "fixed", HasChanges = true },
            default, reply);
        return reports.Single();
    }

    [TestMethod]
    public async Task L1_UnknownEmptyCommandOrInvalidArtifact_FailsClosed()
    {
        var check = new PipelineL1CheckSpec { CheckId = "verify" };
        Assert.IsFalse((await RunCheck(check with { Kind = (PipelineL1CheckKind)999 })).Passed);
        Assert.IsFalse((await RunCheck(check)).Passed);
        Assert.IsFalse((await RunCheck(check with { Command = "  " })).Passed);
        Assert.IsFalse((await RunCheck(check with { Command = "dotnet test" })).Passed);
        var artifact = check with { Kind = PipelineL1CheckKind.RequiredArtifactsExist };
        Assert.IsFalse((await RunCheck(artifact)).Passed);
        Assert.IsFalse((await RunCheck(artifact with { RequiredPaths = [" "] })).Passed);
        Assert.IsFalse((await RunCheck(artifact with { RequiredPaths = [Path.Combine(_tempDir, "platform.db")] })).Passed);
        Assert.IsFalse((await RunCheck(artifact with { RequiredPaths = ["../outside"] })).Passed);
        Assert.IsFalse((await RunCheck(artifact with { RequiredPaths = ["platform.db", "missing"] })).Passed);
        Assert.IsTrue((await RunCheck(artifact with { RequiredPaths = ["platform.db"] })).Passed);
    }

    [TestMethod]
    public async Task L1_GitCleanWorktree_RequiresRealGitStatusIncludingUntrackedAndStagedChanges()
    {
        var clean = new PipelineL1CheckSpec { CheckId = "clean", Kind = PipelineL1CheckKind.GitCleanWorktree };
        Assert.IsFalse((await RunCheck(clean)).Passed);
        async Task Git(string args)
        {
            using var git = Process.Start(new ProcessStartInfo("git", args)
                { WorkingDirectory = _tempDir, UseShellExecute = false, CreateNoWindow = true })!;
            await git.WaitForExitAsync();
            Assert.AreEqual(0, git.ExitCode);
        }
        await Git("init -q");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, ".git", "info", "exclude"), "platform.db*\n");
        var result = await RunCheck(clean);
        Assert.IsTrue(result.Passed, result.Summary);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "new.txt"), "new");
        Assert.IsFalse((await RunCheck(clean)).Passed);
        await Git("add new.txt");
        Assert.IsFalse((await RunCheck(clean)).Passed);
    }

    [TestMethod]
    public async Task L1_JsonSchemaMatch_ValidatesOutputsAndAllFiles()
    {
        var check = new PipelineL1CheckSpec { CheckId = "json", Kind = PipelineL1CheckKind.JsonSchemaMatch };
        const string good = """{"count":2}""";
        Assert.IsFalse((await RunCheck(check, good)).Passed);
        Assert.IsFalse((await RunCheck(check with { SchemaJson = """{"unsupported":1}""" }, good)).Passed);
        check = check with
        {
            SchemaJson = """{"type":"object","required":["count"],"properties":{"count":{"type":"integer","minimum":1}}}"""
        };
        Assert.IsFalse((await RunCheck(check, "{")).Passed);
        Assert.IsFalse((await RunCheck(check, "{}")).Passed);
        Assert.IsFalse((await RunCheck(check, """{"count":0,"count":2}""")).Passed);
        Assert.IsFalse((await RunCheck(check, """{"count":0}""")).Passed);
        Assert.IsTrue((await RunCheck(check, good)).Passed);
        check = check with { RequiredPaths = ["first.json", "second.json"] };
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "first.json"), good);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "second.json"), "{}");
        Assert.IsFalse((await RunCheck(check, good)).Passed);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "second.json"), good);
        Assert.IsTrue((await RunCheck(check)).Passed);
    }

    private static PipelineL1CheckSpec TrxCheck() => new()
    {
        CheckId = "tests", Command = OperatingSystem.IsWindows() ? "copy /y input.xml run.trx" : "cp input.xml run.trx",
        TrxPath = "run.trx", RequiredTests = ["MustRun"], RequiredEvidence = "synthetic"
    };

    private static string Trx(int count, string results) => $"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>{results}</Results>
          <ResultSummary outcome="Completed">
            <Counters total="{count}" executed="{count}" passed="{count}" failed="0" />
          </ResultSummary>
        </TestRun>
        """;
    private const string PassedCase = """<UnitTestResult testName="MustRun" outcome="Passed" />""";

    [TestMethod]
    public async Task L1_ExitZero_BlocksEmptySkippedWrongStaleOrInconsistentTrx()
    {
        var check = TrxCheck();
        var input = Path.Combine(_tempDir, "input.xml");
        const string other = """<UnitTestResult testName="Other" outcome="Passed" />""";
        const string skipped = """<UnitTestResult testName="MustRun" outcome="NotExecuted" />""";
        foreach (var xml in new[]
        {
            "<not-trx/>", "invalid", Trx(0, ""), Trx(1, ""), Trx(1, other), Trx(1, PassedCase + skipped),
            Trx(1, other + skipped).Replace("total=\"1\"", "total=\"2\""),
            Trx(1, PassedCase).Replace("failed=\"0\"", "failed=\"1\""),
            Trx(1, PassedCase).Replace("Completed", "Aborted"),
            Trx(1, PassedCase).Replace("executed=\"1\"", "")
        })
        {
            await File.WriteAllTextAsync(input, xml);
            var result = await RunCheck(check);
            Assert.AreEqual(0, result.ExitCode, result.Summary);
            Assert.IsFalse(result.Passed, xml);
            if (xml == Trx(0, "")) StringAssert.Contains(result.Summary, "执行数为零");
        }
        var withOtherSkipped = Trx(1, PassedCase + skipped.Replace("MustRun", "Other"))
            .Replace("total=\"1\"", "total=\"2\" notExecuted=\"0\"");
        await File.WriteAllTextAsync(input, withOtherSkipped);
        var partial = await RunCheck(check);
        Assert.IsTrue(partial.Passed, partial.Summary);
        Assert.AreEqual(1, partial.Trx!.Skipped);
        await File.WriteAllTextAsync(input, Trx(1, PassedCase));
        var valid = await RunCheck(check);
        Assert.IsTrue(valid.Passed, valid.Summary);
        Assert.AreEqual(0, valid.ExitCode);
        Assert.AreEqual(1, valid.Trx!.Executed);
        Assert.IsFalse((await RunCheck(check with { Command = "echo unchanged" })).Passed);
        Assert.IsFalse((await RunCheck(check with { Command = "exit 1" })).Passed);
    }

    [TestMethod]
    public async Task L1_ValidTrx_RoundTripsThroughDslAndSqlite()
    {
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueTurn("verify", req =>
        {
            File.WriteAllText(Path.Combine(req.WorkingDirectoryPath, "input.xml"), Trx(1, PassedCase));
            return new() { Succeeded = true, Reply = "done" };
        });
        var node = Node("verify", "subAgent") with { CompletionGate = new() { L1Checks = [TrxCheck()] } };
        var service = ApprovedHostService(runner);
        var done = await Drain(service, await Start(service, Graph([node], [])));
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, done.Nodes.Single().Status);
        Assert.IsTrue(done.Handoffs.Single().L1Passed);
        var report = done.Nodes.Single().Verifications.Single().L1Results.Single();
        Assert.AreEqual("synthetic", report.EvidenceSource);
        Assert.AreEqual("MustRun", report.Trx!.PassedTargets.Single());
        Assert.IsFalse(string.IsNullOrEmpty(report.EvidenceFingerprint));
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("device")]
    [DataRow("unknown")]
    [DataRow("blank")]
    public async Task L1_InvalidGate_CannotEscapeThroughL2OrNeedHumanPort(string reason)
    {
        PipelineL1CheckSpec[] checks = reason switch
        {
            "empty" => [],
            "device" => [new() { CheckId = "device", Command = "echo real_device", RequiredEvidence = "real_device" }],
            "unknown" => [new() { CheckId = "unknown", Kind = (PipelineL1CheckKind)999 }],
            _ => [new() { CheckId = "empty", Command = " " }]
        };
        var node = Node("verify", "subAgent") with { CompletionGate = new() { L1Checks = checks, MaxVerificationLoops = 1 } };
        var service = Service();
        var graph = Graph([node, Node("next", "transform")], [Edge("verify", "needHuman", "next")]);
        var runId = await Start(service, graph);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var state = (await service.GetRunAsync(runId))!;
        var verify = state.Nodes.Single(n => n.NodeId == "verify");
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, verify.Status, verify.LastVerificationSummary);
        Assert.IsEmpty(state.Handoffs);
        if (checks.Length != 0) Assert.IsFalse(verify.Verifications.Single().L1Results.Single().Passed);
    }

    [TestMethod]
    public async Task L1_Approval_RechecksPersistedReportsBeforeCompletion()
    {
        var service = ApprovedHostService();
        var node = Node("verify", "subAgent") with
        {
            ApprovalGateMode = PipelineApprovalGateMode.ApproveBeforeHandoff,
            CompletionGate = new() { L1Checks = [new() { CheckId = "verify", Command = "echo ok" }] }
        };
        var id = await Start(service, Graph([node], []));
        var state = await Drain(service, id);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval, state.Nodes.Single().Status);
        await using var cmd = _keepAlive!.CreateCommand();
        cmd.CommandText = "UPDATE pipeline_node_verifications SET l1_results_json='[]' WHERE run_id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        Assert.AreEqual(1, await cmd.ExecuteNonQueryAsync());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApproveNodeAsync(id, "verify"));
        StringAssert.Contains(error.Message, "缺少必验报告");
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval, (await service.GetRunAsync(id))!.Nodes.Single().Status);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task L1_DeterministicComponents_EnforceExplicitGate(bool pass)
    {
        var node = Node("map", "transform", ("template", "hello")) with
        {
            CompletionGate = new() { L1Checks = [new() { CheckId = "verify", Command = pass ? "echo ok" : "exit 1" }] }
        };
        var service = ApprovedHostService();
        var state = await Drain(service, await Start(service, Graph([node], [])));
        Assert.AreEqual(pass ? PipelineNodeLifecycleStatus.Completed : PipelineNodeLifecycleStatus.Failed, state.Nodes.Single().Status);
        Assert.AreEqual(pass, state.Nodes.Single().Verifications.Single().L1Results.Single().Passed);
        Assert.AreEqual(pass, state.Handoffs.Any());
    }
}
