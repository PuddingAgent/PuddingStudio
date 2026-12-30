using System.Diagnostics;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
[TestCategory("Component.PuddingCliRuntime")]
[TestCategory("Domain.Foundation")]
public sealed class HostedCliProcessTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pudding-cli-test-" + Guid.NewGuid().ToString("N"));
    [TestInitialize] public void Init() => Directory.CreateDirectory(root);
    [TestCleanup] public void Clean() => Directory.Delete(root, true);
    private HostedCliProcess ProcessFor(string path, TimeSpan? timeout = null) => new(new("node", Path.Combine(
        AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"), "fixture", null, path, Path.Combine(path, "op.sqlite"), false,
        timeout ?? TimeSpan.FromSeconds(15)));
    private static Task<CliReceipt> Run(HostedCliProcess p, string text, CancellationToken ct = default) =>
        p.RunAsync("op", text, [], (_, _, _, _) => throw new AssertFailedException(), ct);

    [TestMethod]
    public async Task BeyondDetailLimit_RealReporterSendsOnlyAnEphemeralDigest()
    {
        var events = new List<CliStreamEvent>();
        var receipt = await ProcessFor(root).RunAsync("checkpoints", "task", [],
            (_, _, _, _) => throw new AssertFailedException(), default,
            onEvent: (item, _) => { events.Add(item); return ValueTask.CompletedTask; });
        Assert.IsTrue(receipt.Completed, receipt.Reason);
        Assert.AreEqual(256, events.Count(e => e.Type == BridgeEventTypes.ToolCallFinished));
        var checkpoint = events.Single(e => e.Type == BridgeEventTypes.ToolCheckpoint);
        Assert.AreEqual(64, checkpoint.Payload.GetProperty("fingerprint").GetString()!.Length);
        Assert.AreEqual(1, checkpoint.Payload.EnumerateObject().Count());
        var premature = JsonSerializer.SerializeToElement(new
        {
            type = "tool_checkpoint", turnId = "op", fingerprint = new string('a', 64)
        });
        Assert.ThrowsExactly<InvalidDataException>(() => new CliStreamReader("op", "codex").Read(premature));
    }

    [TestMethod]
    public async Task StagedImageIsReadOnlyAndConfinedToPrivateOperationDirectory()
    {
        var original = Path.Combine(root, "original.png");
        var bytes = "image payload"u8.ToArray();
        await File.WriteAllBytesAsync(original, bytes);
        var image = new CliImageInput("vision-first", original, "image/png",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        var state = Path.Combine(root, "private");
        string copy;
        using (var staging = await CliImageStaging.CreateAsync(state, "../unsafe-operation", [image], default))
        {
            copy = staging.Images.Single().Path;
            StringAssert.StartsWith(copy, Path.Combine(state, ".attachments") + Path.DirectorySeparatorChar);
            Assert.IsTrue(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(copy));
        }
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(copy)));
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(original));
    }

    [TestMethod]
    [DataRow("dsh", true, false)]
    [DataRow("codex", false, false)]
    [DataRow("antigravity", true, true)]
    public async Task RejectsImagesOutsideSupportedChatBeforeStaging(string driver, bool userChat, bool peer)
    {
        var worker = new HostedCliProcess(new("node", "unused", driver, null, root, Path.Combine(root, "op.sqlite"),
            false, TimeSpan.FromSeconds(5), UserChat: userChat, PeerReply: peer));
        var result = await worker.RunAsync("operation", "inspect", [],
            (_, _, _, _) => throw new AssertFailedException(), default,
            images: [new("vision-one", Path.Combine(root, "unreadable.png"), "image/png", "unused")]);
        Assert.AreEqual("cli.images_unsupported", result.Reason);
        Assert.IsEmpty(Directory.GetFileSystemEntries(root));
    }

    [TestMethod]
    public async Task ChangedImageAbortsBeforeWorkerStartAndRemovesPartialCopies()
    {
        var original = Path.Combine(root, "original.png");
        var bytes = "image payload"u8.ToArray();
        await File.WriteAllBytesAsync(original, bytes);
        var first = new CliImageInput("vision-first", original, "image/png",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        var worker = new HostedCliProcess(new("node", "unused", "codex", null, root, Path.Combine(root, "op.sqlite"),
            false, TimeSpan.FromSeconds(5), UserChat: true));
        var result = await worker.RunAsync("operation", "", [],
            (_, _, _, _) => throw new AssertFailedException(), default,
            images: [first, first with { ArtifactId = "vision-second", Sha256 = new string('0', 64) }]);
        Assert.AreEqual("cli.images_invalid", result.Reason);
        Assert.IsFalse(File.Exists(Path.Combine(root, "op.sqlite")));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(root, ".attachments")));
        Assert.IsFalse(File.GetAttributes(original).HasFlag(FileAttributes.ReadOnly));
    }

    [TestMethod]
    [DataRow("codex", true)]
    [DataRow("antigravity", true)]
    [DataRow("dsh", false)]
    public void SupportedDriversDeclareImagesForChatAndAssignment(string driver, bool supports)
    {
        var launch = new CliLaunch("node", "", driver, null, root, "", false, TimeSpan.FromSeconds(15));
        foreach (var origin in new BridgeOrigin[] { new BridgeOrigin.UserChat(), new BridgeOrigin.TaskAssignment("assignment"),
                     new BridgeOrigin.WorkflowNode("workflow", "node"), new BridgeOrigin.AgentDelegation("parent") })
        {
            var turn = new BridgeTurn(new("w", "a", "actor", "s", "cli:" + driver, "1"), "t", "op", "r", origin, "task");
            var bridge = new ExternalToolRuntimeBridge(turn, "", launch, [], _ => throw new AssertFailedException(), null!);
            Assert.AreEqual(supports && origin is (BridgeOrigin.UserChat or BridgeOrigin.TaskAssignment), bridge.Capabilities.HasFlag(BridgeCapabilities.ImageInput));
        }
    }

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
    public async Task ListingModelsPrioritizesClaudeSonnet55AndPropagatesWorkerErrors()
    {
        var script = Path.Combine(root, "sort-check.mjs");
        var catalogUrl = new Uri(Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "model-catalog.mjs")).AbsoluteUri;
        File.WriteAllText(script, $$"""
            import { listModels } from '{{catalogUrl}}';
            const fakeStdout = [
              'Fetching available models...',
              'gemini-4-neon-high\tGemini 4 Neon (High)',
              'claude-opus-5-5-high\tClaude Opus 5.5 (High)',
              'claude-sonnet-5-5-low\tClaude Sonnet 5.5 (Low)',
              'claude-sonnet-5-5-medium\tClaude Sonnet 5.5 (Medium)',
              'claude-sonnet-5-5-high\tClaude Sonnet 5.5 (High)',
            ].join('\n');
            const result = await listModels(
              { driver: 'antigravity', executable: '{{Path.Combine(root, "fake-agy.exe").Replace("\\", "\\\\")}}' },
              undefined,
              async () => ({ stdout: fakeStdout })
            );
            console.log(JSON.stringify(Object.keys(result)));
            """);
        using var proc = Process.Start(new ProcessStartInfo("node", $"\"{script}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        var output = (await proc.StandardOutput.ReadToEndAsync()).Trim();
        await proc.WaitForExitAsync();
        Assert.AreEqual(0, proc.ExitCode, await proc.StandardError.ReadToEndAsync());
        var keys = JsonSerializer.Deserialize<string[]>(output)!;
        CollectionAssert.AreEqual(new[]
        {
            "claude-sonnet-5-5-high",
            "claude-sonnet-5-5-medium",
            "claude-sonnet-5-5-low",
            "gemini-4-neon-high",
            "claude-opus-5-5-high",
        }, keys);

        var failingWorker = new HostedCliProcess(new("node", Path.Combine(AppContext.BaseDirectory, "Tools",
            "StudioCliAgents", "hosted-turn.mjs"), "antigravity", Path.Combine(root, "missing-agy.exe"), root, "", false,
            TimeSpan.FromSeconds(15)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failingWorker.ListModelsAsync(default));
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
        public CliNativeToolReview? NativeTool;
        public Task<string> RequestAsync(CliApprovalRequest req, CancellationToken ct)
        {
            Requests++;
            Listing = req.DirectoryListing;
            Read = req.FileRead;
            NativeTool = req.NativeTool;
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

    [TestMethod]
    [DataRow("auto")]
    [DataRow("full")]
    public async Task PermissionModeIsForwardedToWorkerStartFrame(string permissionMode)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, permissionMode)).FullName;
        var worker = new HostedCliProcess(new("node", Path.Combine(AppContext.BaseDirectory, "PuddingCliRuntime", "fixture.mjs"),
            "fixture", null, dir, Path.Combine(dir, "op.sqlite"), false, TimeSpan.FromSeconds(15),
            PermissionMode: permissionMode));
        var receipt = await Run(worker, "echo_permission_mode");
        Assert.IsTrue(receipt.Completed);
        Assert.AreEqual(permissionMode, receipt.Text);
    }

    [TestMethod]
    public async Task NativeToolPeerApprovalForwardsTargetPathAndDeniesUnauthorizedPeer()
    {
        var peerTurn = new BridgeTurn(new("w", "a", "actor", "s", "cli:codex", "1"), "t", "op", "r",
            new BridgeOrigin.AgentDelegation("parent-op"));
        var area = new CliWorkArea(root, false, () => ValueTask.CompletedTask);
        var args = JsonSerializer.SerializeToElement(new
        {
            category = "write",
            toolName = "item/fileChange/requestApproval",
            path = @"C:\Windows\Temp\s10-probe.txt"
        });

        // Without allowPeerNativeTools, delegation cannot invoke studio_native_tool at all.
        var ungranted = new Approval("allow_once");
        var blockedGate = new ScopedCliTools(peerTurn, area, [], ungranted);
        var denied = await blockedGate.ExecuteAsync("c1", "studio_native_tool", args, default);
        Assert.IsFalse(denied.Allowed);
        Assert.AreEqual(0, ungranted.Requests);

        // With allowPeerNativeTools, path and NativePeer=true reach the approval gate and deny reason propagates.
        var guarded = new Approval("deny:高危操作拦截：禁止写入系统目录。");
        var allowedGate = new ScopedCliTools(peerTurn, area, [], guarded, allowPeerNativeTools: true);
        var verdict = await allowedGate.ExecuteAsync("c2", "studio_native_tool", args, default);
        Assert.IsFalse(verdict.Allowed);
        Assert.AreEqual("高危操作拦截：禁止写入系统目录。", verdict.Message);
        Assert.AreEqual(new CliNativeToolReview("write", "item/fileChange/requestApproval",
            @"C:\Windows\Temp\s10-probe.txt", null, root, NativePeer: true), guarded.NativeTool);
    }
}
