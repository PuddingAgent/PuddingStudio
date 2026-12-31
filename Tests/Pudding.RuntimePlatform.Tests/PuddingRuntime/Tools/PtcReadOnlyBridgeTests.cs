using Microsoft.Extensions.Logging.Abstractions;
using Pudding.Ptc;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
[DoNotParallelize]
public sealed class PtcReadOnlyBridgeTests
{
    [TestMethod]
    public void CollectStalePackagesProtectsCurrentPinnedAndUnrecognizedDirectories()
    {
        var root = Directory.CreateTempSubdirectory("ptc-gc-");
        try
        {
            var data = PuddingDataPaths.FromRoot(root.FullName);
            var current = PtcReadOnlyBridge.PackagePath(data);
            var parent = Path.GetDirectoryName(current)!;
            string Package(string? path = null)
            {
                var dir = Directory.CreateDirectory(path ?? Path.Combine(parent, $"worker-{Guid.NewGuid():N}"));
                File.WriteAllText(Path.Combine(dir.FullName, "node.exe"), "fixture");
                File.WriteAllText(Path.Combine(dir.FullName, "worker.cjs"), "fixture");
                return dir.FullName;
            }
            Package(current);
            var busy = Package();
            var old = Package();
            var foreign = Package(Path.Combine(parent, "worker-local"));
            var mixed = Package();
            File.WriteAllText(Path.Combine(mixed, "user.pdf"), "keep");
            using (File.OpenRead(Path.Combine(busy, "worker.cjs")))
            {
                Assert.AreEqual(1, PtcReadOnlyBridge.CollectStalePackages(data, default));
                Assert.IsFalse(Directory.Exists(old));
                foreach (var path in new[] { current, busy, foreign, mixed })
                    Assert.IsTrue(File.Exists(Path.Combine(path, "node.exe")));
            }
            Assert.AreEqual(1, PtcReadOnlyBridge.CollectStalePackages(data, default));
            Assert.IsFalse(Directory.Exists(busy));
            Assert.AreEqual(0, PtcReadOnlyBridge.CollectStalePackages(data, default));
        }
        finally { root.Delete(true); }
    }

    private static readonly PuddingDataPaths Paths = PuddingDataPaths.FromRoot(
        Path.Combine(AppContext.BaseDirectory, "ptc-tests"));
    private const string Read = """inspect(await tools.file_read({path: "src/A.cs", head_lines: 5}))""";

    private static readonly MessageOrigin Origin = new()
    {
        FromKind = "user", FromId = "sample-user", MessageType = "chat"
    };

    private sealed class PtcSampleScope : IPtcReadScope, IAgentWorkspaceGuard, IDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "ptc-samples", Guid.NewGuid().ToString("N"));
        public List<PtcReadEvent> Events { get; } = [];
        public List<string> Checks { get; } = [];
        public bool RefuseContent, FailAudit, DenyFile;
        public Func<string, bool>? OnRelease;
        private readonly List<FileStream> _pins = [];

        public PtcSampleScope()
        {
            Directory.CreateDirectory(Path.Combine(Root, "src"));
            foreach (var name in new[] { "A.cs", "B.cs", "Hidden.cs" })
            {
                var file = Path.Combine(Root, "src", name);
                File.WriteAllText(file, name == "A.cs" ? "// CancellationToken" : "// unrelated");
                _pins.Add(File.OpenRead(file));
            }
        }
        public void Dispose()
        {
            foreach (var pin in _pins) pin.Dispose();
            Directory.Delete(Root, true);
        }
        public bool Includes(string path, bool directory)
            => directory ? path == "src" : path is "src/A.cs" or "src/B.cs";
        public bool CanRelease(string path, string text) => !RefuseContent && (OnRelease?.Invoke(path) ?? true) &&
            text.EndsWith(path == "src/A.cs" ? "// CancellationToken" : "// unrelated", StringComparison.Ordinal);
        public ValueTask RecordAsync(PtcReadEvent item, CancellationToken ct)
        {
            if (FailAudit && item.Phase == "started") throw new IOException("audit interrupted");
            Events.Add(item);
            return ValueTask.CompletedTask;
        }
        public WorkspaceGuardDecision CanExecuteTool(string agent, string tool)
        {
            Checks.Add(agent + "/" + tool);
            return DenyFile && tool == "file_read" ? WorkspaceGuardDecision.Deny("blocked") : WorkspaceGuardDecision.Allow();
        }
        public WorkspaceGuardDecision CanRead(string agent, string root, string path) =>
            root == Root && agent == "agent" ? WorkspaceGuardDecision.Allow() : WorkspaceGuardDecision.Deny("scope");
        public WorkspaceGuardDecision CanWrite(string agent, string root, string path) => throw new InvalidOperationException();

        public ToolInvocationRequest Parent => new()
        {
            ToolName = "run_code", ToolCallId = "root", ArgumentsJson = "{}", SessionId = "session", AgentInstanceId = "agent",
            WorkspaceId = "ws", WorkingDirectory = Root, CapabilityPolicy = new() { AllowedToolNames = ["file_read", "list_dir"] },
            DiscoverableToolIds = new HashSet<string> { "list_dir", "file_read" },
            ExecutionIdentity = new() { Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "conversation",
                RunId = "run", TraceId = "trace", ToolCallId = "root" }
        };

        public PtcReadOnlyBridge Bridge(IAgentFirewall? firewall = null, bool noAuth = false)
        {
            var registry = new PuddingToolRegistry([new FileReadTool(), new ListDirectoryTool()]);
            var executor = new PuddingToolExecutionService(registry, new SandboxExecutor(NullLogger<SandboxExecutor>.Instance),
                NullLogger<PuddingToolExecutionService>.Instance, firewall: firewall,
                authorizationService: noAuth ? null : new InMemoryToolAuthorizationService());
            return new PtcReadOnlyBridge(new ToolInvocationService(executor, this), registry, this, Paths);
        }

        public static PtcReadDispatch Dispatch(PtcBudget? budget = null) =>
            new(budget ?? new(10), new(), new Dictionary<string, int>(StringComparer.Ordinal), 4);

        public Task<PtcResult> Run(string code = Read, ToolInvocationRequest? parent = null, MessageOrigin? origin = null,
            PtcBudget? budget = null, IAgentFirewall? firewall = null, PtcReadDispatch? dispatch = null)
            => Bridge(firewall).RunAsync(parent ?? Parent, origin ?? Origin, this, code, dispatch ?? Dispatch(budget), default);
    }

    [TestInitialize]
    public void Prepare()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive(); return; }
        var directory = PtcReadOnlyBridge.PackagePath(Paths);
        if (!Directory.Exists(directory))
            PtcPackage.Provision(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "nodejs", "node.exe"), directory);
    }

    [TestMethod]
    public async Task IndependentFileTicketsOverlapAndCommitInOrder()
    {
        using var sample = new PtcSampleScope();
        using var secondFinished = new ManualResetEventSlim();
        sample.OnRelease = path =>
        {
            // The first ticket cannot complete without a result from the other real read.
            if (path == "src/A.cs") return secondFinished.Wait(TimeSpan.FromSeconds(5));
            secondFinished.Set();
            return true;
        };
        var dispatch = PtcSampleScope.Dispatch() with { Limits = new(Parallelism: 2) };
        var result = await sample.Run("""
            const values = await Promise.all(["A", "B"].map(name =>
              tools.file_read({path: "src/" + name + ".cs", head_lines: 2})))
            inspect(values.map(v => v.text.includes("CancellationToken")))
            """, dispatch: dispatch);
        Assert.AreEqual(PtcStatus.Ok, result.Status);
        Assert.AreEqual(2, result.PeakConcurrency);
        Assert.AreEqual("[true,false]", result.Output.Single().GetRawText());
        CollectionAssert.AreEqual(sample.Events.Where(e => e.Phase == "accepted").Select(e => e.Ordinal).ToArray(),
            sample.Events.Where(e => e.Phase == "terminal").Select(e => e.Ordinal).ToArray());
        Assert.AreEqual(7, dispatch.Budget.Remaining);
    }

    [TestMethod]
    public async Task DirectoryFeedsRealReadsAndOnlySummarySurvives()
    {
        using var sample = new PtcSampleScope();
        var budget = new PtcBudget(4);
        var result = await sample.Run("""
            const dir = await tools.list_dir({ path: "src", pattern: "*.cs", max_entries: 16 })
            const hits = await Promise.all(dir.entries.map(async f => {
              const page = await tools.file_read({path:"src/" + f.path, head_lines:40})
              return page.text.includes("CancellationToken") ? f.path : null
            }))
            inspect({truncated:dir.truncated, matches:hits.filter(Boolean)})
            """, budget: budget);
        Assert.AreEqual(PtcStatus.Ok, result.Status, string.Join(",", sample.Events));
        Assert.AreEqual(3, result.Attempted);
        Assert.AreEqual(1, result.PeakConcurrency);
        Assert.AreEqual(0, budget.Remaining);
        Assert.AreEqual("""{"truncated":true,"matches":["A.cs"]}""", result.Output.Single().GetRawText());
        CollectionAssert.AreEqual(new[] { "agent/run_code", "agent/list_dir", "agent/file_read", "agent/file_read" },
            sample.Checks);
        Assert.HasCount(9, sample.Events);
        Assert.AreEqual(3, sample.Events.Select(i => i.ChildCallId).Distinct().Count());
        foreach (var child in sample.Events.GroupBy(i => i.ChildCallId))
        {
            Assert.IsTrue(child.All(i => i.RunId == "run" && i.RootCallId == "root" && i.ChildCallId != "root"));
            CollectionAssert.AreEqual(new[] { "accepted", "started", "terminal" }, child.Select(i => i.Phase).ToArray());
        }
    }

    [TestMethod]
    public async Task ScopeAndIdentityAreMandatoryBeforeStartup()
    {
        using var sample = new PtcSampleScope();
        var budget = new PtcBudget(8);
        var denied = await Task.WhenAll(
            sample.Run(origin: Origin with { IsUnboundChannelSender = true }, budget: budget),
            sample.Run(parent: sample.Parent with { WorkingDirectory = null }, budget: budget),
            sample.Run(parent: sample.Parent with { DiscoverableToolIds = new HashSet<string> { "list_dir" } }, budget: budget),
            sample.Run(parent: sample.Parent with { CapabilityPolicy = new() { AllowedToolNames = ["file_read"] } }, budget: budget),
            sample.Run(parent: sample.Parent with { ExecutionIdentity = sample.Parent.ExecutionIdentity! with
                { Kind = RuntimeExecutionKind.SubAgent } }, budget: budget),
            sample.Bridge(noAuth: true).RunAsync(sample.Parent, Origin, sample, Read, PtcSampleScope.Dispatch(budget), default));
        Assert.IsTrue(denied.All(r => r.Status == PtcStatus.Denied));
        Assert.AreEqual(8, budget.Remaining);
        Assert.IsEmpty(sample.Events);
    }

    [TestMethod]
    [DataRow("../outside.cs")]
    [DataRow("src/Hidden.cs")]
    [DataRow("src/A.cs:stream")]
    [DataRow("C:/outside.cs")]
    public async Task UnauthorizedPathCannotReachTool(string path)
    {
        using var sample = new PtcSampleScope();
        var result = await sample.Run(Read.Replace("src/A.cs", path, StringComparison.Ordinal));
        Assert.AreEqual(PtcStatus.Denied, result.Status);
        Assert.IsFalse(sample.Events.Any(i => i.Phase == "started"));
        Assert.IsEmpty(result.Output);
        CollectionAssert.AreEqual(new[] { "agent/run_code" }, sample.Checks);
    }

    [TestMethod]
    public async Task ApprovalAndContentChecksCannotBeCaughtInScript()
    {
        foreach (var expected in new[] { PtcStatus.Denied, PtcStatus.HostError, PtcStatus.InvalidArguments })
        {
            using var sample = new PtcSampleScope { RefuseContent = expected == PtcStatus.Denied, FailAudit = expected == PtcStatus.HostError };
            var read = expected == PtcStatus.InvalidArguments ? Read.Replace("5}", "5, limit_lines:2}") : Read;
            var result = await sample.Run("try { " + read + " } catch {} inspect(true)");
            Assert.AreEqual(expected, result.Status);
            Assert.IsEmpty(result.Output);
            Assert.AreEqual(expected, sample.Events.Last().Status);
        }
    }

    [TestMethod]
    public async Task DispatchBlocksReorderedRepeatsAndKnownStalledCalls()
    {
        using var sample = new PtcSampleScope();
        var dispatch = PtcSampleScope.Dispatch() with { MaxSameToolRepeat = 1 };
        var first = await sample.Run(dispatch: dispatch);
        Assert.AreEqual(PtcStatus.Ok, first.Status);
        const string reordered = """/* different program */ await tools.file_read({head_lines:5,path:"src/A.cs"})""";
        Assert.AreEqual(PtcStatus.Denied, (await sample.Run(reordered, dispatch: dispatch)).Status);
        var key = dispatch.Repeats.Keys.Single();
        for (var i = 0; i < 2; i++)
            dispatch.Failures.Observe(key, new() { Success = false, Output = "", Error = "same failure", ExitCode = 1 });
        var retry = dispatch with { MaxSameToolRepeat = 5 };
        Assert.AreEqual(PtcStatus.Denied, (await sample.Run(dispatch: retry)).Status);
        Assert.AreEqual(1, sample.Events.Count(e => e.Phase == "started"));
        Assert.AreEqual(4, dispatch.Budget.Remaining);
    }

    [TestMethod]
    public async Task WorkspaceGuardCanStillRefuseInsideTheFacade()
    {
        using var sample = new PtcSampleScope { DenyFile = true };
        var result = await sample.Run();
        Assert.AreEqual(PtcStatus.Denied, result.Status);
        CollectionAssert.AreEqual(new[] { "agent/run_code", "agent/file_read" }, sample.Checks);
        Assert.IsFalse(sample.Events.Any(e => e.Phase == "started"));
    }

    private sealed class WaitingFirewall(ToolApprovalDecision disposition) : IAgentFirewall
    {
        public FirewallContext? Seen;
        public Task<FirewallDecision> EvaluateAsync(FirewallContext ctx, CancellationToken ct)
        {
            Seen = ctx;
            return Task.FromResult(FirewallDecision.Deny("private reason", FirewallGate.Authorization, disposition, null));
        }
    }

    [TestMethod]
    [DataRow(ToolApprovalDecision.NeedHuman, PtcStatus.HumanDecisionRequired)]
    [DataRow(ToolApprovalDecision.DeferredDependency, PtcStatus.DependencyWait)]
    public async Task WaitStatusSurvivesAndOriginCannotBeSubstituted(ToolApprovalDecision disposition, PtcStatus wait)
    {
        using var sample = new PtcSampleScope();
        var firewall = new WaitingFirewall(disposition);
        var result = await sample.Run(firewall: firewall);
        Assert.AreEqual(wait, result.Status);
        Assert.AreEqual(0, result.Started);
        Assert.AreEqual(0, result.PeakConcurrency);
        Assert.AreEqual(0, result.Failed);
        Assert.IsEmpty(result.Output);
        Assert.AreEqual("agent", firewall.Seen!.AgentInstanceId);
        Assert.AreEqual("session", firewall.Seen.SessionId);
        Assert.AreEqual("file_read", firewall.Seen.ToolId);
        Assert.AreEqual(sample.Root, firewall.Seen.WorkingDirectory);
        Assert.IsFalse(sample.Events.Any(e => e.Phase == "started"));
    }

    [TestMethod]
    public async Task SameNameReplacementNeverExecutesOrReceivesAdmission()
    {
        using var sample = new PtcSampleScope();
        var registry = new PuddingToolRegistry([new FileReadTool()]);
        var executor = new PuddingToolExecutionService(registry, new SandboxExecutor(NullLogger<SandboxExecutor>.Instance),
            NullLogger<PuddingToolExecutionService>.Instance, authorizationService: new InMemoryToolAuthorizationService());
        var facade = new ToolInvocationService(executor, sample);
        var pin = new ToolExecutionBinding(new FileReadTool(), (_, _) => throw new InvalidOperationException());
        var result = await facade.InvokeCoreAsync(sample.Parent with
            { ToolName = "file_read", ArgumentsJson = """{"path":"src/A.cs"}""" }, pin, default);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(403, result.ExitCode);
        Assert.IsFalse(pin.Started);
    }
}
