using System.Diagnostics;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
public sealed class HostedCliProcessTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pudding-cli-test-" + Guid.NewGuid().ToString("N"));
    [TestInitialize] public void Init() => Directory.CreateDirectory(root);
    [TestCleanup] public void Clean() => Directory.Delete(root, true);
    private HostedCliProcess ProcessFor(string path, TimeSpan? timeout = null) => new(new("node", Path.Combine(
        AppContext.BaseDirectory, "fixture.mjs"), "fixture", null, path, Path.Combine(path, "op.sqlite"), false,
        timeout ?? TimeSpan.FromSeconds(15)));
    private static Task<CliReceipt> Run(HostedCliProcess p, string text, CancellationToken ct = default) =>
        p.RunAsync("op", text, [], (_, _, _, _) => throw new AssertFailedException(), ct);

    [TestMethod]
    public async Task ListingModelsDoesNotStartATurnOrWriteAReceipt()
    {
        var worker = new HostedCliProcess(new("node", Path.Combine(AppContext.BaseDirectory, "Tools",
            "StudioCliAgents", "hosted-turn.mjs"), "dsh", null, root, "", true, TimeSpan.FromSeconds(15)));
        var choices = await worker.ListModelsAsync(default);
        Assert.AreEqual("DeepSeek V4.1 Flash", choices["deepseek-flash"]);
        Assert.AreEqual("DeepSeek V4 Pro", choices["deepseek-v4-pro"]);
        Assert.IsEmpty(Directory.GetFiles(root));
    }

    [TestMethod]
    [DataRow("lost_ack", true)]
    [DataRow("crash", false)]
    public async Task CrashRecoversSavedReceiptOrReportsUnknownWithoutReexecution(string text, bool completed)
    {
        var worker = ProcessFor(root);
        var first = await Run(worker, text);
        Assert.AreEqual(completed, first.Completed);
        Assert.AreEqual(completed ? null : "cli.interrupted", first.Reason);
        Assert.AreEqual(first, await Run(worker, text));
        Assert.AreEqual("1", File.ReadAllText(Path.Combine(root, "executions")));
    }
    [TestMethod]
    public async Task ConcurrentOperationsHaveIndependentWorkingDirectories()
    {
        var dirs = new[] { "one", "two" }.Select(x => Directory.CreateDirectory(Path.Combine(root, x)).FullName).ToArray();
        var results = await Task.WhenAll(dirs.Select((d, i) => Run(ProcessFor(d), i.ToString())));
        CollectionAssert.AreEqual(new[] { "0", "1" }, results.Select(r => r.Text).ToArray());
        Assert.IsTrue(dirs.All(d => File.ReadAllText(Path.Combine(d, "executions")) == "1"));
    }
    [TestMethod]
    public async Task TimedOutProcessAndDescendantExit()
    {
        var result = await Run(ProcessFor(root, TimeSpan.FromSeconds(3)), "hang");
        Assert.AreEqual("cli.timeout", result.Reason);
        var pid = int.Parse(File.ReadAllText(Path.Combine(root, "child")));
        Assert.IsFalse(Process.GetProcesses().Any(p => p.Id == pid && !p.HasExited));
    }
    private sealed class Approval(string verdict) : ICliApprovalGate
    {
        public int Requests;
        public CliDirectoryListing? Listing;
        public CliFileRead? Read;
        public Task<string> RequestAsync(CliApprovalRequest req, CancellationToken ct)
        {
            Requests++;
            Listing = req.DirectoryListing;
            Read = req.FileRead;
            req.Approval.ValidateDecision(req.Approval, "actor");
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => req.Approval.ValidateDecision(req.Approval, "other"));
            return Task.FromResult(verdict);
        }
    }
    [TestMethod]
    [DataRow("allow_once", true, "allow_once")]
    [DataRow("deny", false, "cli.approval_denied")]
    [DataRow("timeout", false, "cli.approval_timeout")]
    public async Task AcpDirectoryApprovalIsForOneExplicitDirectoryAndOneCall(string verdict, bool allowed, string reason)
    {
        var turn = new BridgeTurn(new("w","a","actor","s","cli:antigravity","1"),"t","op","r",new BridgeOrigin.UserChat());
        var approval = new Approval(verdict);
        var area = new CliWorkArea(root, false, () => ValueTask.CompletedTask);
        const string prompt = @"看一下，D:\CodeProject\PuddingAgent";
        var gate = new ScopedCliTools(turn, area, [], approval, prompt);
        const string name = "studio_list_directory";
        var args = JsonSerializer.SerializeToElement(new { path = @"D:\CodeProject\PuddingAgent" });
        foreach (var path in new[] { @"D:\CodeProject", @"D:\elsewhere", @"D:\CodeProject\..\x", @"D:\*" })
            Assert.IsFalse((await gate.ExecuteAsync(path, name, JsonSerializer.SerializeToElement(new { path }), default)).Allowed);
        Assert.IsFalse((await new ScopedCliTools(turn, area, [], approval).ExecuteAsync("unmanaged", name, args, default)).Allowed);
        var result = await gate.ExecuteAsync("dir", name, args, default);
        Assert.AreEqual(allowed, result.Allowed);
        Assert.AreEqual(reason, result.Message);
        Assert.AreEqual(new CliDirectoryListing(@"D:\CodeProject\PuddingAgent", root), approval.Listing);
        Assert.IsFalse((await gate.ExecuteAsync("dir", name, args, default)).Allowed);
        Assert.AreEqual(1, approval.Requests);
    }

    [TestMethod]
    [DataRow("allow_once", true, "allow_once")]
    [DataRow("deny", false, "cli.read_denied")]
    [DataRow("timeout", false, "cli.read_timeout")]
    [DataRow("outside_project", false, "cli.read_scope")]
    public async Task FileReadsRequireAManagedUserTurnAndAFreshDecision(string verdict, bool allowed, string reason)
    {
        var turn = new BridgeTurn(new("w","a","actor","s","cli:antigravity","1"),"t","op","r",new BridgeOrigin.UserChat());
        var approval = new Approval(verdict);
        var area = new CliWorkArea(root, false, () => ValueTask.CompletedTask);
        var gate = new ScopedCliTools(turn, area, [], approval, "我们开始");
        const string name = "studio_read_file";
        const string file = @"D:\Project\code_map.md";
        var args = JsonSerializer.SerializeToElement(new { path = file });
        foreach (var path in new[] { @"D:\..\x.md", @"D:\.git\x.md", @"D:\a.md:other.md", "x.md", @"\\server\x.md", @"D:\secrets.json" })
            Assert.IsFalse((await gate.ExecuteAsync(path, name, JsonSerializer.SerializeToElement(new { path }), default)).Allowed);
        Assert.IsFalse((await new ScopedCliTools(turn, area, [], approval).ExecuteAsync("peer", name, args, default)).Allowed);
        Assert.IsFalse((await gate.ExecuteAsync("extra", name, JsonSerializer.SerializeToElement(new { path = file, other = true }), default)).Allowed);
        var result = await gate.ExecuteAsync("read", name, args, default);
        Assert.AreEqual(new CliFileRead(file, root, false), approval.Read);
        Assert.AreEqual(allowed, result.Allowed);
        Assert.AreEqual(reason, result.Message);
        Assert.IsFalse((await gate.ExecuteAsync("read", name, args, default)).Allowed);
        Assert.AreEqual(1, approval.Requests);
        await new ScopedCliTools(turn, area, [], approval, "读取 " + file).ExecuteAsync("next", name, args, default);
        Assert.AreEqual(new CliFileRead(file, root, true), approval.Read);
    }

    [TestMethod]
    [DataRow("allow_once", true)]
    [DataRow("deny", false)]
    [DataRow("timeout", false)]
    public async Task GrantScopeApprovalAndReplayGuardTheOnlyWritableFile(string verdict, bool allowed)
    {
        var turn = new BridgeTurn(new("w","a","actor","s","cli:codex","1"),"t","op","r",new BridgeOrigin.UserChat());
        var approval = new Approval(verdict);
        var gate = new ScopedCliTools(turn, new(root,true,() => ValueTask.CompletedTask), ["studio_save_note"], approval);
        var args = JsonSerializer.SerializeToElement(new { text = "example" });
        var extra = JsonSerializer.SerializeToElement(new { text = "bad", path = "../outside" });
        Assert.IsFalse((await gate.ExecuteAsync("other","studio_save_note",extra,default)).Allowed);
        Assert.IsFalse((await gate.ExecuteAsync("bad","unregistered",args,default)).Allowed);
        Assert.AreEqual(allowed,(await gate.ExecuteAsync("call","studio_save_note",args,default)).Allowed);
        Assert.IsFalse((await gate.ExecuteAsync("call","studio_save_note",args,default)).Allowed);
        Assert.AreEqual(allowed ? 1 : 0, Directory.GetFiles(root).Length);
        Assert.IsNull(approval.Listing);
        Assert.AreEqual(1, approval.Requests);
    }
}
