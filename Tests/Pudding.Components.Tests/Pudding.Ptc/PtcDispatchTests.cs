using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Ptc;
using System.Text.Json;

namespace Pudding.PtcTests;

[TestClass]
[TestCategory("Component.Pudding.Ptc")]
[TestCategory("Domain.Extensions")]
[DoNotParallelize]
public sealed class PtcDispatchTests
{
    [TestMethod]
    public async Task RollingPoolFillsAndCommitsInSubmissionOrder()
    {
        using var f = new PtcFixture();
        f.Hold(1, 2, 3, 4, 5);
        for (int i = 1; i <= 5; i++) f.Call(i);
        var run = f.Run();
        var started = new List<int>();
        for (int i = 0; i < 4; i++) started.Add(await f.NextStart());
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4 }, started);
        f.Release(3);
        Assert.AreEqual(5, await f.NextStart());
        Assert.IsFalse(f.Replies.Reader.TryPeek(out _));
        foreach (int n in new[] { 5, 4, 2, 1 }) f.Release(n);
        for (int n = 1; n <= 5; n++) Assert.AreEqual(n, await f.NextReply());
        f.Finish();
        var result = await run;
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.AreEqual(4, result.PeakConcurrency);
        Assert.AreEqual(5, f.Accepted.Select(a => a.Id).Distinct().Count());
        Assert.IsTrue(f.Accepted.All(c => c.RootCallId == "root-1"));
        Assert.IsTrue(f.Stopped);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExclusiveWaitsForCommitAndBlocksLaterReads(bool declared)
    {
        using var f = new PtcFixture { BlockCommit = 2, ForceExclusive = declared ? 0 : 2 };
        f.Hold(1);
        f.Call(1);
        if (declared) f.Exclusive(2); else f.Call(2);
        f.Call(3);
        var run = f.Run();
        Assert.AreEqual(1, await f.NextStart());
        f.Release(1);
        await f.Committing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(2, await f.NextStart());
        Assert.IsFalse(f.Begun.Reader.TryPeek(out _));
        Assert.AreEqual(1, await f.NextReply());
        f.CommitGate.TrySetResult();
        Assert.AreEqual(3, await f.NextStart());
        Assert.AreEqual(2, await f.NextReply());
        Assert.AreEqual(3, await f.NextReply());
        f.Finish();
        Assert.AreEqual(1, (await run).PeakConcurrency);
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(4, 1)]
    public async Task LimitOneOrSameArgumentsNeverOverlap(int cap, int secondId)
    {
        using var f = new PtcFixture();
        f.Hold(1, 2);
        f.Call(1);
        f.Call(2, secondId);
        var run = f.Run(new(Parallelism: cap));
        Assert.AreEqual(1, await f.NextStart());
        f.Release(1);
        Assert.AreEqual(2, await f.NextStart());
        f.Release(2);
        for (int i = 1; i <= 2; i++) Assert.AreEqual(i, await f.NextReply());
        f.Finish();
        Assert.AreEqual(1, (await run).PeakConcurrency);
    }

    [TestMethod]
    public async Task ReverseCompletionCannotCrossDiscoveryCommit()
    {
        using var f = new PtcFixture { BlockCommit = 3 };
        f.Hold(1, 2);
        f.Call(1);
        f.Call(2);
        f.Exclusive(3);
        f.Call(4);
        var run = f.Run();
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, new[] { await f.NextStart(), await f.NextStart() });
        f.Release(2);
        f.Release(1);
        await f.Committing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(3, await f.NextStart());
        Assert.IsFalse(f.Begun.Reader.TryPeek(out _));
        Assert.AreEqual(1, await f.NextReply());
        Assert.AreEqual(2, await f.NextReply());
        f.CommitGate.TrySetResult();
        Assert.AreEqual(4, await f.NextStart());
        Assert.AreEqual(3, await f.NextReply());
        Assert.AreEqual(4, await f.NextReply());
        f.Finish();
        Assert.AreEqual(PtcStatus.Ok, (await run).Status);
    }

    [TestMethod]
    public async Task OverBudgetCancelsLiveAndAbandonsQueued()
    {
        using var f = new PtcFixture();
        var budget = new PtcBudget(3);
        f.Hold(1);
        f.Call(1);
        var run = f.Run(new(Parallelism: 1), budget);
        Assert.AreEqual(1, await f.NextStart());
        f.Call(2);
        f.Call(3);
        var result = await run;
        Assert.AreEqual(PtcStatus.BudgetExceeded, result.Status);
        Assert.AreEqual(2, result.Attempted);
        Assert.AreEqual(1, result.Started);
        Assert.AreEqual(0, budget.Remaining);
        Assert.HasCount(2, f.Commits);
        Assert.AreEqual(PtcStatus.BudgetExceeded, (await f.Run(budget: budget)).Status);
    }

    [TestMethod]
    [DataRow("run_code", PtcStatus.Denied)]
    [DataRow("READ", PtcStatus.Denied)]
    [DataRow("read", PtcStatus.InvalidArguments)]
    public async Task InvalidBindsConsumeAllowanceAndCannotExecute(string name, PtcStatus expected)
    {
        using var f = new PtcFixture();
        var budget = new PtcBudget(6);
        f.Frame(new { type = "call", seq = 1, name, args = new { id = 1, extra = true } });
        var result = await f.Run(budget: budget);
        Assert.AreEqual(expected, result.Status);
        Assert.AreEqual(4, budget.Remaining);
        Assert.AreEqual(0, result.Started);
        Assert.AreEqual((1, expected), f.Commits.Single());
    }

    [TestMethod]
    public async Task PolicyWaitNeverBecomesToolFailure()
    {
        using var f = new PtcFixture { StopOnPrepare = 1 };
        f.Call(1);
        var result = await f.Run();
        Assert.AreEqual(PtcStatus.HumanDecisionRequired, result.Status);
        Assert.AreEqual(0, result.Started);
        Assert.AreEqual(0, result.Failed);
    }

    [TestMethod]
    public async Task PartialFailureSurvivesSuccessfulFinish()
    {
        using var f = new PtcFixture { Reply = c => c.Ordinal == 1 ? new(PtcStatus.Failed) :
            new(PtcStatus.Ok, JsonSerializer.SerializeToElement(3)) };
        f.Call(1);
        f.Call(2);
        var run = f.Run();
        await f.NextReply();
        await f.NextReply();
        f.Frame(new { type = "inspect", value = "命中" });
        f.Finish();
        var result = await run;
        Assert.AreEqual(PtcStatus.Partial, result.Status);
        Assert.AreEqual(1, result.Failed);
        Assert.AreEqual("命中", result.Output.Single().GetString());
    }

    [TestMethod]
    public async Task InspectUsesBytesAndNeverReturnsPartialJson()
    {
        using var f = new PtcFixture();
        f.Frame(new { type = "inspect", value = 42 });
        f.Frame(new { type = "inspect", value = "测试" });
        f.Finish();
        var result = await f.Run(new(InspectBytes: 9));
        Assert.AreEqual(42, result.Output.Single().GetInt32());
        Assert.IsTrue(result.OutputTruncated);
    }

    [TestMethod]
    public async Task MalformedHostResponseCannotReachProgram()
    {
        using var f = new PtcFixture { Reply = _ => new(PtcStatus.Ok, JsonSerializer.SerializeToElement("oops")) };
        f.Call(1);
        Assert.AreEqual(PtcStatus.InvalidResult, (await f.Run()).Status);
        Assert.IsFalse(f.Replies.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task CommitFailureTerminatesBeforeAnyFurtherExclusiveCall()
    {
        using var f = new PtcFixture { ThrowOnCommit = 1 };
        f.Exclusive(1);
        f.Call(2);
        Assert.AreEqual(PtcStatus.HostError, (await f.Run()).Status);
        Assert.AreEqual(1, f.Commits.Count(c => c.Seq == 1));
        Assert.AreEqual(1, await f.NextStart());
        Assert.IsFalse(f.Begun.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task ReturningWithUnawaitedCallCancelsItAndDropsOutput()
    {
        using var f = new PtcFixture();
        f.Hold(1);
        f.Call(1);
        var run = f.Run();
        await f.NextStart();
        f.Frame(new { type = "inspect", value = 1 });
        f.Finish();
        var result = await run;
        Assert.AreEqual(PtcStatus.UnfinishedCalls, result.Status);
        Assert.IsEmpty(result.Output);
        Assert.HasCount(1, f.Commits);
    }

    [TestMethod]
    [DataRow(false, PtcStatus.Cancelled)]
    [DataRow(true, PtcStatus.DrainIncomplete)]
    public async Task ParentCancellationIsBounded(bool stuck, PtcStatus expected)
    {
        using var f = new PtcFixture { IgnoreCancel = stuck ? 1 : 0 };
        using var cts = new CancellationTokenSource();
        f.Hold(1);
        f.Call(1);
        var run = f.Run(new(DrainMs: 200), ct: cts.Token);
        await f.NextStart();
        cts.Cancel();
        try { Assert.AreEqual(expected, (await run.WaitAsync(TimeSpan.FromSeconds(3))).Status); }
        finally { f.Release(1); }
    }

    [TestMethod]
    [DataRow(PtcStatus.HumanDecisionRequired)]
    [DataRow(PtcStatus.DependencyWait)]
    public async Task TicketWaitStopsWithoutCountingFailure(PtcStatus wait)
    {
        using var f = new PtcFixture { Reply = _ => new(wait) };
        f.Exclusive(1);
        f.Call(2);
        var result = await f.Run();
        Assert.AreEqual(wait, result.Status);
        Assert.AreEqual(1, result.Started);
        Assert.AreEqual(0, result.Failed);
        Assert.IsFalse(f.Replies.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task StuckCommitDoesNotCauseReentryOrBlockCancellation()
    {
        using var f = new PtcFixture { BlockCommit = 1, IgnoreCancel = 1 };
        using var cts = new CancellationTokenSource();
        f.Exclusive(1);
        f.Call(2);
        var run = f.Run(new(DrainMs: 200), ct: cts.Token);
        await f.Committing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();
        try
        {
            Assert.AreEqual(PtcStatus.DrainIncomplete, (await run.WaitAsync(TimeSpan.FromSeconds(3))).Status);
            Assert.HasCount(1, f.Commits);
        }
        finally { f.CommitGate.TrySetResult(); }
    }

    [TestMethod]
    public async Task SilentWorkerTimesOut()
    {
        using var f = new PtcFixture();
        Assert.AreEqual(PtcStatus.Timeout, (await f.Run(new(TimeoutMs: 100))).Status);
    }
}
