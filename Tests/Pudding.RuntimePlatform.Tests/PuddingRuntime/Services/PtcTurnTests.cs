using System.Text;
using Pudding.Ptc;
using PuddingCode.Tools;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class PtcTurnTests
{
    private static ToolExecutionRequest DummyRequest() => new()
    {
        ToolCallId = "ptc-root-1",
        ArgumentsJson = """{"description":"test","code":"inspect(1)"}""",
        Context = new ToolExecutionContext
        {
            WorkspaceId = "ws-ptc",
            SessionId = "sess-ptc",
            AgentInstanceId = "agent-ptc",
        },
    };

    [TestMethod]
    public async Task PtcProgramTool_Denied_IncludesStatusCountsChildErrorAndPreserves403()
    {
        var ptcResult = new PtcResult(PtcStatus.Denied, [], false, Attempted: 2, Started: 1, Failed: 1, PeakConcurrency: 1);
        var childFailures = new[]
        {
            new PtcChildFailure(1, "file_write", PtcStatus.Denied, "firewall denied path"),
        };
        var tool = new PtcProgramTool(
            _ => Task.FromResult((ptcResult, "")),
            hybrid: true,
            getChildFailures: () => childFailures,
            stripAsync: (text, _) => Task.FromResult(text));

        var exec = await tool.ExecuteAsync(DummyRequest(), CancellationToken.None);

        Assert.IsFalse(exec.Success);
        Assert.AreEqual(403, exec.ExitCode);
        Assert.IsNotNull(exec.Error);
        StringAssert.StartsWith(exec.Error, PtcTurn.Stopped);
        StringAssert.Contains(exec.Error, "未获允许");
        StringAssert.Contains(exec.Error, "status=Denied");
        StringAssert.Contains(exec.Error, "attempted=2");
        StringAssert.Contains(exec.Error, "started=1");
        StringAssert.Contains(exec.Error, "failed=1");
        StringAssert.Contains(exec.Error, "file_write");
        StringAssert.Contains(exec.Error, "firewall denied path");
    }

    [TestMethod]
    public async Task PtcProgramTool_BudgetExceeded_IncludesAttemptedStartedFailedCounts()
    {
        var ptcResult = new PtcResult(PtcStatus.BudgetExceeded, [], false, Attempted: 3, Started: 2, Failed: 1, PeakConcurrency: 1);
        var tool = new PtcProgramTool(
            _ => Task.FromResult((ptcResult, "")),
            hybrid: false,
            getChildFailures: () => [],
            stripAsync: (text, _) => Task.FromResult(text));

        var exec = await tool.ExecuteAsync(DummyRequest(), CancellationToken.None);

        Assert.IsFalse(exec.Success);
        Assert.IsNotNull(exec.Error);
        StringAssert.StartsWith(exec.Error, PtcTurn.Stopped);
        StringAssert.Contains(exec.Error, "额度");
        StringAssert.Contains(exec.Error, "status=BudgetExceeded");
        StringAssert.Contains(exec.Error, "attempted=3");
        StringAssert.Contains(exec.Error, "started=2");
        StringAssert.Contains(exec.Error, "failed=1");
    }

    [TestMethod]
    [DataRow(PtcStatus.Failed, 0, 0, 0)]
    [DataRow(PtcStatus.Failed, 1, 1, 1)]
    [DataRow(PtcStatus.Timeout, 1, 1, 0)]
    [DataRow(PtcStatus.DrainIncomplete, 1, 1, 0)]
    public void UnconfirmedOrFailedCallsDoNotCountAsCompleted(PtcStatus status, int attempted, int started, int failed)
    {
        var message = PtcTurn.FormatFailureMessage(new(status, [], false, attempted, started, failed, 1));
        Assert.DoesNotContain("次工具调用成功", message);
        StringAssert.Contains(message, $"status={status}");
    }

    [TestMethod]
    public async Task PtcProgramTool_PreservesDependencyWait428AndHumanDecision403Mappings()
    {
        var depTool = new PtcProgramTool(
            _ => Task.FromResult((new PtcResult(PtcStatus.DependencyWait, [], false, 1, 1, 0, 1), "")),
            hybrid: true,
            getChildFailures: () => [new PtcChildFailure(1, "shell", PtcStatus.DependencyWait, "waiting on approval")]);

        var depExec = await depTool.ExecuteAsync(DummyRequest(), CancellationToken.None);
        Assert.IsFalse(depExec.Success);
        Assert.AreEqual(428, depExec.ExitCode);
        Assert.AreEqual(ToolResultStatuses.DependencyWait, depExec.Status);
        StringAssert.Contains(depExec.Error!, "status=DependencyWait");
        StringAssert.Contains(depExec.Error!, "shell");

        var humanTool = new PtcProgramTool(
            _ => Task.FromResult((new PtcResult(PtcStatus.HumanDecisionRequired, [], false, 1, 0, 0, 0), "")),
            hybrid: true,
            getChildFailures: () => [new PtcChildFailure(1, "git_push", PtcStatus.HumanDecisionRequired, "needs human confirmation")]);

        var humanExec = await humanTool.ExecuteAsync(DummyRequest(), CancellationToken.None);
        Assert.IsFalse(humanExec.Success);
        Assert.AreEqual(403, humanExec.ExitCode);
        Assert.AreEqual(ToolResultStatuses.HumanDecisionRequired, humanExec.Status);
        StringAssert.Contains(humanExec.Error!, "status=HumanDecisionRequired");
        StringAssert.Contains(humanExec.Error!, "git_push");
    }

    [TestMethod]
    public async Task PtcProgramTool_FailureMessage_RedactsVaultSecretsAndTruncatesTo1KB()
    {
        var stripCalled = false;
        var longError = "token=sk-secret-value-12345 detail=" + new string('z', 2000);
        var ptcResult = new PtcResult(PtcStatus.Failed, [], false, Attempted: 1, Started: 1, Failed: 1, PeakConcurrency: 1);
        var tool = new PtcProgramTool(
            _ => Task.FromResult((ptcResult, "")),
            hybrid: true,
            getChildFailures: () => [new PtcChildFailure(1, "http_fetch", PtcStatus.Failed, longError)],
            stripAsync: (text, _) =>
            {
                stripCalled = true;
                return Task.FromResult(text.Replace("sk-secret-value-12345", "[REDACTED]", StringComparison.Ordinal));
            });

        var exec = await tool.ExecuteAsync(DummyRequest(), CancellationToken.None);

        Assert.IsFalse(exec.Success);
        Assert.IsTrue(stripCalled, "Failure message must pass through vault stripping.");
        Assert.IsNotNull(exec.Error);
        Assert.DoesNotContain("sk-secret-value-12345", exec.Error);
        StringAssert.Contains(exec.Error, "[REDACTED]");
        StringAssert.Contains(exec.Error, "status=Failed");
        StringAssert.Contains(exec.Error, "http_fetch");
        Assert.IsLessThanOrEqualTo(
            PtcTurn.MaxFailureMessageBytes,
            Encoding.UTF8.GetByteCount(exec.Error),
            $"Failure message must stay within {PtcTurn.MaxFailureMessageBytes} UTF-8 bytes.");
        StringAssert.EndsWith(exec.Error, "...");
    }
}
