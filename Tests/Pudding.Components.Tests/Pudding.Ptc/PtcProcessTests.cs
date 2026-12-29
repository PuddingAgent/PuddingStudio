using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Ptc.Windows;
using Pudding.Ptc;

namespace Pudding.PtcTests;

[TestClass]
[TestCategory("Component.Pudding.Ptc")]
[TestCategory("Domain.Extensions")]
[DoNotParallelize]
public sealed class PtcProcessTests
{
    internal static readonly string NodePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
    internal static readonly string Package = Path.Combine(AppContext.BaseDirectory,
        "worker-test-" + typeof(PtcPackage).Module.ModuleVersionId.ToString("N")[..12]);

    [TestInitialize]
    public void Provision()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive(); return; }
        if (!Directory.Exists(Package)) PtcPackage.Provision(NodePath, Package);
    }

    private static Task<PtcResult> RunAsync(PtcFixture host, string code, PtcLimits? limits = null, CancellationToken ct = default)
        => new PtcRunner(Package).RunAsync(PtcFixture.Program(limits) with { Code = code }, host, ct);

    [TestMethod]
    public async Task PreparedWorkerConsumesOneSlotAndOneProgram()
    {
        using var host = new PtcFixture();
        var runner = new PtcRunner(Package);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var first = await runner.PrepareAsync(deadline.Token);
        using var second = await runner.PrepareAsync(deadline.Token);
        using var timeout = new CancellationTokenSource(100);
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.PrepareAsync(timeout.Token));
        second.Dispose();
        var budget = new PtcBudget(1);
        var program = PtcFixture.Program(budget: budget) with { Code = "const value: number = 7; inspect(value)" };
        var result = await first.RunAsync(program, host, deadline.Token);
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.AreEqual(7, result.Output.Single().GetInt32());
        Assert.AreEqual(0, budget.Remaining);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.RunAsync(program, host, deadline.Token));
        using var third = await runner.PrepareAsync(deadline.Token);
        using var fourth = await runner.PrepareAsync(deadline.Token);
    }

    [TestMethod]
    public async Task PreparedWorkerNeverRunsAfterCancellationOrBudgetRefusal()
    {
        using var host = new PtcFixture();
        var runner = new PtcRunner(Package);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var first = await runner.PrepareAsync(deadline.Token);
        using var second = await runner.PrepareAsync(deadline.Token);
        var cancelled = await first.RunAsync(PtcFixture.Program(), host, new CancellationToken(true));
        Assert.AreEqual(PtcStatus.Cancelled, cancelled.Status);
        var rejected = await second.RunAsync(PtcFixture.Program(budget: new(0)), host, deadline.Token);
        Assert.AreEqual(PtcStatus.BudgetExceeded, rejected.Status);
        Assert.IsEmpty(host.Accepted);
        using var third = await runner.PrepareAsync(deadline.Token);
        using var fourth = await runner.PrepareAsync(deadline.Token);
    }

    [TestMethod]
    public async Task TypeScriptCanFanOutAndUsePreviousResults()
    {
        using var host = new PtcFixture();
        host.Hold(2, 3);
        var task = RunAsync(host, """
            const n: number = await tools.discover({})
            const batch = await Promise.all([tools.read({id: n}), tools.read({id: n+1})])
            inspect({ total: batch.reduce((x, y) => x + y, 0) })
            """);
        await Task.WhenAny(task, host.Begun.Reader.WaitToReadAsync().AsTask());
        if (task.IsCompleted) Assert.Fail((await task).Status.ToString());
        Assert.AreEqual(1, await host.NextStart());
        CollectionAssert.AreEquivalent(new[] { 2, 3 }, new[] { await host.NextStart(), await host.NextStart() });
        host.Release(3);
        host.Release(2);
        var result = await task;
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.AreEqual(2, result.PeakConcurrency);
        Assert.AreEqual(5, result.Output.Single().GetProperty("total").GetInt32());
        Assert.AreEqual(3, result.Attempted);
    }

    [TestMethod]
    public async Task CaughtLocalFailureDoesNotConsumeASequenceNumberOrBudget()
    {
        using var host = new PtcFixture();
        var budget = new PtcBudget(3);
        var program = PtcFixture.Program(budget: budget) with
        {
            Code = """
                await tools.read({id:1})
                try { await tools.read({id:undefined}) } catch {}
                try { await tools.read({id:'x'.repeat(524288)}) } catch {}
                inspect(await tools.read({id:7}))
                """
        };
        var result = await new PtcRunner(Package).RunAsync(program, host);
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.IsNull(result.ProgramFault);
        Assert.AreEqual(2, result.Output.Single().GetInt32());
        CollectionAssert.AreEqual(new[] { 1, 7 }, host.Accepted.Select(c => c.Arguments.GetProperty("id").GetInt32()).ToArray());
        Assert.AreEqual(0, budget.Remaining);
    }

    [TestMethod]
    [DataRow("inspect(data.task_id)", PtcProgramFault.UndefinedInspection)]
    [DataRow("inspect({id:data.task.task_id,detail:data.detail})", PtcProgramFault.UndefinedInspection)]
    [DataRow("await tools.call({name:'create',args:{parent:data.task_id}})", PtcProgramFault.UndefinedArgument)]
    [DataRow("tools.call({name:'create',args:{parent:data.task_id}})", PtcProgramFault.UndefinedArgument)]
    [DataRow("Promise.resolve().then(() => inspect(data.task_id))", PtcProgramFault.UndefinedInspection)]
    [DataRow("await tools.call({name:'create',args:{parent:NaN}})", PtcProgramFault.InvalidArgument)]
    [DataRow("data.self=data; inspect(data)", PtcProgramFault.InvalidInspection)]
    [DataRow("inspect(raw.task.task_id)", PtcProgramFault.TypeError)]
    [DataRow("JSON.parse(data)", PtcProgramFault.SyntaxError)]
    [DataRow("throw Object.assign(Error('PRIVATE'),{name:'TypeError'})", PtcProgramFault.Runtime)]
    [DataRow("throw {get name(){throw Error('PRIVATE')}}", PtcProgramFault.Runtime)]
    public async Task SuccessfulTextReplyFollowedByProgramFailureOnlyReportsCategory(string tail, PtcProgramFault fault)
    {
        using var host = new PtcFixture();
        host.Reply = _ => new(PtcStatus.Ok, JsonSerializer.SerializeToElement("""{"task":{"task_id":"PRIVATE"}}"""));
        var program = PtcFixture.Program() with
        {
            Catalog = new([new("call", PtcType.Object(new("name", PtcType.Text), new("args", PtcType.JsonObject)), PtcType.Text)]),
            Code = """
                const raw = await tools.call({name:'create',args:{}})
                const data = JSON.parse(raw)
                inspect(data.task.task_id)

                """ + tail
        };
        var result = await new PtcRunner(Package).RunAsync(program, host);
        Assert.AreEqual(PtcStatus.Failed, result.Status);
        Assert.AreEqual(fault, result.ProgramFault);
        Assert.AreEqual((1, 1, 0), (result.Attempted, result.Started, result.Failed));
        Assert.AreEqual((1, PtcStatus.Ok), host.Commits.Single());
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public async Task RejectionHandledWithinTheTurnDoesNotStopLaterCalls()
    {
        using var host = new PtcFixture();
        var result = await RunAsync(host, """
            const bad = tools.read({id:undefined})
            await Promise.resolve()
            const replies = await Promise.allSettled([bad, tools.read({id:7})])
            inspect(replies.map(r => r.status))
            """);
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.IsNull(result.ProgramFault);
        Assert.AreEqual(1, result.Attempted);
        Assert.AreEqual("""["rejected","fulfilled"]""", result.Output.Single().GetRawText());
    }

    [TestMethod]
    public async Task CompileFailureAndRejectedToolAreDistinct()
    {
        using var host = new PtcFixture();
        var invalid = await RunAsync(host, "const x: number = ");
        Assert.AreEqual(PtcProgramFault.Compile, invalid.ProgramFault);
        Assert.IsEmpty(host.Accepted);
        host.Reply = _ => new(PtcStatus.Failed);
        var rejected = await RunAsync(host, "await tools.read({id:1})");
        Assert.AreEqual(PtcProgramFault.ToolFailure, rejected.ProgramFault);
        Assert.AreEqual(1, rejected.Failed);
    }

    [TestMethod]
    public async Task EmptyProgramOutputIsNotAnImplicitReturn()
    {
        using var host = new PtcFixture();
        var result = await RunAsync(host, "return 'private value'");
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public async Task ExcessiveOutputIsTruncatedAtWholeValue()
    {
        using var host = new PtcFixture();
        var result = await RunAsync(host, "inspect(7, '测'.repeat(5000), 8)");
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.IsTrue(result.OutputTruncated);
        Assert.AreEqual(7, result.Output.Single().GetInt32());
    }

    [TestMethod]
    public async Task RealProgramCannotSeeHostGlobalsOrDynamicCompilation()
    {
        using var host = new PtcFixture();
        var result = await RunAsync(host, """
            let refused = false
            try { Function('return 1')() } catch { refused = true }
            inspect([typeof process, typeof require, typeof fetch, typeof Worker, typeof Buffer, refused])
            """);
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.AreEqual("""["undefined","undefined","undefined","undefined","undefined",true]""", result.Output.Single().GetRawText());
    }

    [TestMethod]
    public async Task ProgramDeadlineStopsBusyLoopAndNextProgramIsFresh()
    {
        using var host = new PtcFixture();
        var timed = await RunAsync(host, "globalThis.previous = true; while(true) {}", new(TimeoutMs: 2000));
        Assert.AreEqual(PtcStatus.Timeout, timed.Status);
        var fresh = await RunAsync(host, "inspect(typeof globalThis.previous)");
        Assert.AreEqual(PtcStatus.Ok, fresh.Status);
        Assert.AreEqual("undefined", fresh.Output.Single().GetString());
    }

    [TestMethod]
    public async Task CancelOutstandingRealSubcall()
    {
        using var host = new PtcFixture();
        host.Hold(1);
        using var cts = new CancellationTokenSource();
        var running = RunAsync(host, "await tools.read({ id: 1 })", ct: cts.Token);
        await host.NextStart();
        cts.Cancel();
        Assert.AreEqual(PtcStatus.Cancelled, (await running.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.HasCount(1, host.Commits);
    }

    [TestMethod]
    public async Task ConcurrentProgramsHaveSeparateProfilesAndState()
    {
        using var first = new PtcFixture();
        using var second = new PtcFixture();
        var runner = new PtcRunner(Package);
        first.Hold(1);
        var a = runner.RunAsync(PtcFixture.Program() with { Code = "globalThis.secret = 123; await tools.read({id:1})" }, first);
        await first.NextStart();
        try
        {
            var b = await runner.RunAsync(PtcFixture.Program() with { Code = "inspect(typeof globalThis.secret)" }, second);
            Assert.AreEqual(PtcStatus.Ok, b.Status);
            Assert.AreEqual("undefined", b.Output.Single().GetString());
        }
        finally { first.Release(1); }
        Assert.AreEqual(PtcStatus.Ok, (await a).Status);
    }

    [TestMethod]
    [DataRow("try { await tools.read({id:1, extra:2}) } catch {} inspect(true)", PtcStatus.InvalidArguments)]
    [DataRow("const x: number = ", PtcStatus.Failed)]
    [DataRow("await import('node:fs')", PtcStatus.Failed)]
    public async Task NoInvalidProgramCanInvokeAHostTool(string source, PtcStatus status)
    {
        using var host = new PtcFixture();
        var result = await RunAsync(host, source);
        Assert.AreEqual(status, result.Status);
        Assert.AreEqual(0, result.Started);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public void RefuseUnpinnedBinary()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive(); return; }
        Assert.Throws<InvalidDataException>(() =>
        {
            if (OperatingSystem.IsWindows()) PtcPackage.Verify(new MemoryStream([1]), new MemoryStream([2]));
        });
    }

    [TestMethod]
    public async Task WorkerCanStart()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive(); return; }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var worker = IsolatedProcess.Start(Package, cts.Token);
        using var reg = cts.Token.Register(worker.Stop);
        System.Text.Json.JsonElement ready;
        try { ready = await worker.ReadAsync(cts.Token); }
        catch (EndOfStreamException) { Assert.Fail(worker.StartupError()); return; }
        Assert.AreEqual("ready", PtcProtocol.Text(ready, "type"));
        Assert.AreEqual(PtcProtocol.Version, ready.GetProperty("version").GetInt32());
        using var process = System.Diagnostics.Process.GetProcessById(worker.Id);
        Console.WriteLine($"Worker ready in {timer.ElapsedMilliseconds} ms, peak working set {process.PeakWorkingSet64} bytes.");
        PtcNative.Limits limits = worker.ReadLimits();
        Assert.AreEqual(1u, limits.Basic.ActiveProcessLimit);
        Assert.AreEqual((nuint)(256 * 1024 * 1024), limits.ProcessMemory);
        Assert.AreNotEqual(0u, limits.Basic.Flags & PtcNative.KillOnClose);
        Assert.Throws<IOException>(() =>
        {
            using var writing = File.OpenWrite(Path.Combine(Package, "worker.cjs"));
        });
        worker.Stop();
        Assert.IsTrue(process.WaitForExit(3000));
    }
}
