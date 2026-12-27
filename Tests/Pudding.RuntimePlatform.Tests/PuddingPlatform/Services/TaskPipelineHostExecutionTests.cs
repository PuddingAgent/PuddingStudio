using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using PuddingCode.Pipelines;
using PuddingCode.Tools;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Pipelines;
using PuddingRuntime.Services.Tools;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    private SqliteTaskPipelineService HostService(string? setting, IToolApprovalService? approval,
        ScriptedPipelineNodeRunner? runner = null) =>
        new(_dbFactory!, new WorkspaceIsolationManager(), runner ?? new(), NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => _tempDir, toolApproval: approval,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Pipelines:AllowHostCodeExecution"] = setting }).Build());

    private static Mock<IToolApprovalService> Approval(ToolApprovalDecision decision)
    {
        var approval = new Mock<IToolApprovalService>(MockBehavior.Strict);
        approval.Setup(a => a.CheckAsync(It.IsAny<ToolApprovalExecutionRequest>(),
            It.IsAny<ToolDescriptor>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ToolApprovalCheckResult
            { IsApproved = decision == ToolApprovalDecision.Approved, Disposition = decision, Message = "fixture" });
        return approval;
    }

    private SqliteTaskPipelineService ApprovedHostService(ScriptedPipelineNodeRunner? runner = null) =>
        HostService("true", Approval(ToolApprovalDecision.Approved).Object, runner);

    private static PipelineGraphDocument CodeGraph(string language, string code, string id = "A_1-z", int timeout = 60) =>
        Graph([Node(id, "codeExec", ("language", language), ("code", code), ("timeoutSeconds", timeout.ToString()))], []);

    [TestMethod]
    [DataRow("../escape")]
    [DataRow("a..b")]
    [DataRow("a/b")]
    [DataRow("a\\b")]
    [DataRow("a:b")]
    [DataRow("a\n")]
    [DataRow("中文")]
    public async Task HostCode_InvalidNodeId_RejectedBeforeSave(string id)
    {
        var service = ApprovedHostService();
        var controller = new TaskPipelineApiController(service);
        var source = PipelineDslJson.Serialize(CodeGraph("python", "pass", id));
        Assert.IsInstanceOfType<BadRequestObjectResult>(controller.ConvertDsl(new(source, "json", "json")));
        var response = await controller.SaveDefinition("default", new(source, "json", null), default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(response.Result);
        Assert.IsEmpty(await service.ListDefinitionsAsync("default"));
    }

    [TestMethod]
    [DataRow("python")]
    [DataRow("csharp")]
    public async Task HostCode_WorkspaceWriterCannotExecuteByDefault(string language)
    {
        var service = Service();
        var controller = new TaskPipelineApiController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "writer"), new Claim(ClaimTypes.Role, "Write")], "fixture"))
                }
            }
        };
        var graph = CodeGraph(language, "print(123)");
        var save = await controller.SaveDefinition("default", new(PipelineDslJson.Serialize(graph), "json", null), default);
        Assert.IsInstanceOfType<OkObjectResult>(save.Result);
        var start = await controller.StartRun("default", new(graph.GraphId, null, null, null, null, null), default);
        var run = (TaskPipelineRunRecord)((OkObjectResult)start.Result!).Value!;
        Assert.AreEqual("writer", run.CreatedBy);
        var node = (await Drain(service, run.RunId)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        StringAssert.Contains(node.LastVerificationSummary!, "未启用");
        Assert.IsFalse(Directory.Exists(Path.Combine(node.WorkingDirectoryPath!, ".pudding-codeexec")));
    }

    [TestMethod]
    public async Task HostCode_UnifiedApprovalAuditsDecisionAndScriptDigest()
    {
        var audit = new InMemoryToolApprovalAuditStore();
        var reviewer = new Mock<IToolApprovalReviewer>();
        reviewer.Setup(r => r.ReviewAsync(It.IsAny<ToolApprovalTicketRequest>(), It.IsAny<ToolApprovalIdentity>(),
            It.IsAny<ToolDescriptor>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ToolApprovalReviewResult
            { Decision = ToolApprovalDecision.Denied, DecisionReason = "fixture" });
        var service = HostService("true", new InMemoryToolApprovalService(reviewer.Object,
            new InMemoryToolApprovalTicketStore(), new InMemoryToolApprovalAllowlistStore(), audit));
        var id = await Start(service, CodeGraph("python", "print('script-marker')"));
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, (await Drain(service, id)).Nodes.Single().Status);
        var entry = (await audit.ListAsync()).Single(e => e.ToolId == "pipeline_host_code");
        Assert.AreEqual(ToolApprovalDecision.Denied, entry.Decision);
        StringAssert.Contains(entry.ArgumentsJson!, id);
        StringAssert.Contains(entry.ArgumentsJson!, "sha256");
        Assert.DoesNotContain("script-marker", entry.ArgumentsJson!);
    }

    [TestMethod]
    public async Task HostCode_OldRunWithInvalidNodeIdRejectedBeforeApproval()
    {
        var approval = Approval(ToolApprovalDecision.Approved);
        var service = HostService("true", approval.Object);
        var id = await Start(service, CodeGraph("python", "pass"));
        await using var command = _keepAlive!.CreateCommand();
        command.CommandText = """
            UPDATE pipeline_runs SET definition_json=replace(definition_json,'A_1-z','../old') WHERE run_id=$id;
            UPDATE pipeline_node_runs SET node_id='../old' WHERE run_id=$id;
            """;
        command.Parameters.AddWithValue("$id", id);
        Assert.AreEqual(2, await command.ExecuteNonQueryAsync());
        var node = (await Drain(service, id)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        Assert.AreEqual(PipelineNodeIds.Error, node.LastVerificationSummary);
        approval.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task HostCode_ApprovalFault_FailsClosedWithoutReturningRawError()
    {
        var approval = new Mock<IToolApprovalService>();
        approval.Setup(a => a.CheckAsync(It.IsAny<ToolApprovalExecutionRequest>(), It.IsAny<ToolDescriptor>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("private-error"));
        var service = HostService("true", approval.Object);
        var id = await Start(service, CodeGraph("python", "pass"));
        var node = (await Drain(service, id)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        Assert.DoesNotContain("private-error", node.LastVerificationSummary!);
        Assert.IsFalse(Directory.Exists(Path.Combine(node.WorkingDirectoryPath!, ".pudding-codeexec")));
    }

    [TestMethod]
    [DataRow("python", null)]
    [DataRow("csharp", "false")]
    [DataRow("py", "invalid")]
    public async Task HostCode_ExistingRun_RechecksConfigurationBeforeWritingScripts(string language, string? setting)
    {
        var origin = ApprovedHostService();
        var id = await Start(origin, CodeGraph(language, "print(123)"));
        var approval = Approval(ToolApprovalDecision.Approved);
        var service = HostService(setting, approval.Object);
        var node = (await Drain(service, id)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        StringAssert.Contains(node.LastVerificationSummary!, "未启用");
        Assert.IsFalse(Directory.Exists(Path.Combine(node.WorkingDirectoryPath!, ".pudding-codeexec")));
        approval.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(ToolApprovalDecision.Denied)]
    [DataRow(ToolApprovalDecision.NeedHuman)]
    [DataRow(ToolApprovalDecision.DeferredDependency)]
    public async Task HostCode_RequiresApproval_WithoutLoggingScript(ToolApprovalDecision? decision)
    {
        var approval = decision.HasValue ? Approval(decision.Value) : null;
        var service = HostService("true", approval?.Object);
        var id = await Start(service, CodeGraph("cs", "Console.WriteLine(123);"));
        var node = (await Drain(service, id)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        Assert.IsFalse(Directory.Exists(Path.Combine(node.WorkingDirectoryPath!, ".pudding-codeexec")));
        approval?.Verify(a => a.CheckAsync(It.Is<ToolApprovalExecutionRequest>(r =>
                r.WorkspaceId == "default" && r.ToolId == "pipeline_host_code" && r.ActualArgumentsJson!.Contains(id)
                && r.ActualArgumentsJson.Contains("sha256") && !r.ActualArgumentsJson.Contains("WriteLine")),
            It.Is<ToolDescriptor>(d => d.PermissionLevel == PuddingCode.Models.ToolPermissionLevel.High),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostCode_L1CommandsCannotBypassGate(bool enabled)
    {
        var approval = Approval(ToolApprovalDecision.Denied);
        var service = enabled ? HostService("true", approval.Object) : Service();
        var node = Node("verify", "transform", ("template", "hello")) with
        {
            CompletionGate = new() { L1Checks = [new() { CheckId = "verify", Command = "echo ok > executed.txt" }] }
        };
        var result = (await Drain(service, await Start(service, Graph([node], [])))).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, result.Status);
        Assert.IsNull(result.Verifications.Single().L1Results.Single().ExitCode);
        Assert.IsFalse(File.Exists(Path.Combine(result.WorkingDirectoryPath!, "executed.txt")));
        Assert.HasCount(enabled ? 1 : 0, approval.Invocations);
    }

    [TestMethod]
    public async Task HostCode_CSharp_Approved_ProducesStructuredOutput()
    {
        var service = ApprovedHostService();
        var id = await Start(service, CodeGraph("csharp", """Console.WriteLine("{\"answer\":42}");"""));
        var node = (await Drain(service, id)).Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, node.Status, node.LastReply);
        using var json = JsonDocument.Parse(node.OutputJson!);
        Assert.AreEqual(42, json.RootElement.GetProperty("parsedJson").GetProperty("answer").GetInt32());
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task HostCode_Python_StripsAmbientEnvironment_DrainsBothPipesAndBoundsPersistedOutput()
    {
        const string script = """
            import os, sys
            assert "PIPELINE_TEST_SECRET" not in os.environ
            assert os.environ["PUDDING_NODE_ID"] == "A_1-z"
            assert os.environ["PUDDING_RUN_ID"].startswith("prun_")
            assert os.path.isfile(os.environ["PUDDING_UPSTREAM_FILE"])
            assert os.path.samefile(os.environ["PUDDING_WORKDIR"], os.getcwd())
            sys.stdout.write("42" + " " * 1000000 + "invalid")
            sys.stderr.write("x" * 1000000)
            """;
        var service = ApprovedHostService();
        var id = await Start(service, CodeGraph("python", script));
        var previous = Environment.GetEnvironmentVariable("PIPELINE_TEST_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("PIPELINE_TEST_SECRET", "fixture");
            var node = (await Drain(service, id)).Nodes.Single();
            Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, node.Status, node.LastReply);
            using var json = JsonDocument.Parse(node.OutputJson!);
            var output = json.RootElement;
            Assert.IsTrue(output.GetProperty("stdoutTruncated").GetBoolean());
            Assert.IsTrue(output.GetProperty("stderrTruncated").GetBoolean());
            Assert.AreEqual(PipelineHostProcess.MaxOutputChars, output.GetProperty("stderr").GetString()!.Length);
            Assert.AreEqual("42", output.GetProperty("stdout").GetString());
            Assert.AreEqual(JsonValueKind.Null, output.GetProperty("parsedJson").ValueKind);
        }
        finally { Environment.SetEnvironmentVariable("PIPELINE_TEST_SECRET", previous); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HostCode_TimeoutOrRunCancellation_StopsChildProcess(bool cancel)
    {
        var marker = Path.Combine(_tempDir, "child.pid");
        var script = $$"""
            import os, pathlib, subprocess, sys, time
            child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
            path = pathlib.Path({{JsonSerializer.Serialize(marker)}})
            path.with_suffix(".tmp").write_text(str(child.pid))
            path.with_suffix(".tmp").replace(path)
            time.sleep(30)
            """;
        var service = ApprovedHostService();
        var id = await Start(service, CodeGraph("python", script, timeout: cancel ? 20 : 5));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var step = service.ExecuteNextReadyNodeAsync(id, limit.Token);
        try
        {
            while (!File.Exists(marker) && !step.IsCompleted) await Task.Delay(30, limit.Token);
            Assert.IsTrue(File.Exists(marker), (await service.GetRunAsync(id))!.Nodes.Single().LastReply);
            using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, limit.Token)));
            Assert.IsFalse(child.HasExited);
            if (cancel) await service.CancelRunAsync(id, ct: limit.Token);
            Assert.AreEqual(!cancel, await step);
            Assert.IsTrue(child.WaitForExit(3000), "节点结束后子进程仍在运行。");
            var node = (await service.GetRunAsync(id))!.Nodes.Single();
            Assert.AreEqual(cancel ? PipelineNodeLifecycleStatus.Cancelled : PipelineNodeLifecycleStatus.Failed, node.Status);
            if (!cancel) StringAssert.Contains(node.LastVerificationSummary!, "超时");
        }
        finally
        {
            await limit.CancelAsync();
            try { await step; } catch (OperationCanceledException) { }
        }
    }
}
