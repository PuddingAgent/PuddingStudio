using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent.Tests;

internal static class Calls
{
    public static Lease Lease => new() { LeaseId = "abc", WorkspaceId = "default", SlotId = "one" };

    public static ControlFrame Welcome(ulong generation = 1) => new()
    {
        Generation = generation, HelloAck = new()
        {
            Version = 1, HeartbeatSeconds = 15, MaxFrameBytes = 4194304, MaxQueuedBytes = 8388608, MaxInFlightOps = 16
        }
    };

    public static ControlFrame Grant(int duration = 60000) => new()
    {
        Generation = 1, Lease = new() { Lease = Lease, ExpiresUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + duration }
    };

    public static ToolCall Call(string tool, object args) => new()
    {
        Tool = tool, Lease = Lease, Arguments = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(args))
    };

    public static ControlFrame Execute(string id, string tool, object args)
    {
        var data = Call(tool, args).ToByteString();
        return new()
        {
            Generation = 1, Execute = new()
            {
                OpId = id, Payload = data, PayloadHash = ByteString.CopyFrom(SHA256.HashData(data.Span))
            }
        };
    }

    public static ControlFrame Ack(NodeFrame frame) => new()
    {
        Generation = frame.Generation,
        Ack = new()
        {
            OpId = frame.Output?.OpId ?? frame.Receipt.OpId,
            ThroughSeq = frame.Output?.Seq ?? frame.Receipt.LastSeq,
            FinalReceipt = frame.Receipt != null
        }
    };
}

[Trait("Component", "PuddingNode.Agent")]
public sealed class EngineTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("node-test-").FullName;
    private readonly NodeEgressGuard _guard = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private NodeEngine _engine = null!;
    private Workspace Slot => new(_dir, Calls.Lease);
    private Task<NodeFrame> Next() => _engine.NextAsync(_timeout.Token);

    public Task InitializeAsync()
    {
        _engine = new(_dir, new(_dir, _guard));
        _engine.Connect(Calls.Welcome());
        _engine.Receive(Calls.Grant());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        await _guard.DisposeAsync();
        _timeout.Dispose();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void MetricsCoverBothVolumesAndCacheAnIndependentCopy()
    {
        var beat = _engine.Heartbeat();
        Assert.Equal(1UL, beat.Generation);
        var m = beat.Heartbeat.Metrics;
        Assert.True(m.HasDiskFreeBytes && m.HasRootDiskFreeBytes && m.HasMemAvailableBytes);
        Assert.InRange(m.DiskFreeBytes, 0, m.DiskTotalBytes);
        Assert.InRange(m.RootDiskFreeBytes, 0, m.RootDiskTotalBytes);
        Assert.InRange(m.MemAvailableBytes, 1, m.MemTotalBytes);
        Assert.True(m.CpuCores > 0);
        Assert.True(Version.TryParse(m.DaemonVersion, out _));
        var copy = m.Clone();
        m.ClearDiskFreeBytes();
        Assert.Equal(copy, _engine.Heartbeat().Heartbeat.Metrics);
        Assert.Equal((45UL, 110UL), NodeMetricsSampler.ParseCpuTimes("cpu  10 20 30 40 5 2 2 1 7 9"));
        Assert.Null(NodeMetricsSampler.ParseCpuTimes("cpu  1 broken"));
    }

    [Fact]
    public async Task ReprobeDoesNotBlockPingAndReplacesStaleHelloOnReconnect()
    {
        Assert.True(_engine.Hello([]).SupportsProbes);
        var hello = _engine.Hello(Enumerable.Range(0, 64).Select(i => new Capability { Key = $"k{i}" })
            .Append(new() { Key = "shell.sh", Value = "true" }).Append(new() { Key = "tool.rg", Value = "true" }));
        Assert.Equal(64, hello.Facts.Count);
        Assert.Equal(["shell.sh", "tool.rg"], hello.ProbeKeys);
        Assert.Equal(1u, hello.ToolProtocolVersion);
        Assert.Contains("file.grep", hello.SupportedTools);
        _engine.Receive(new() { Generation = 1, Reprobe = new() { Seq = 97 } }, _timeout.Token);
        _engine.Receive(new() { Generation = 1, Ping = new() { Seq = 42 } });
        Assert.Equal(42UL, (await Next()).Pong.Seq);
        var reply = await Next();
        Assert.Equal(1UL, reply.Generation);
        Assert.Equal(97UL, reply.Capabilities.Seq);
        Assert.Equal(hello.SupportedTools, reply.Capabilities.SupportedTools);
        Assert.Contains(OperatingSystem.IsWindows() ? "shell.cmd" : "shell.sh", reply.Capabilities.ProbeKeys);
        Assert.Equal(reply.Capabilities.ProbeKeys, _engine.Hello([]).ProbeKeys);
        Assert.Contains(reply.Capabilities.Facts, f => f.Key == "daemon.version");
        Assert.Equal(reply.Capabilities.Facts, _engine.Hello([new() { Key = "old" }]).Facts);
        _engine.Receive(new() { Generation = 1, Ping = new() { Seq = 43 } });
        _engine.Connect(Calls.Welcome(2));
        _engine.Receive(new() { Generation = 2, Ping = new() { Seq = 44 } });
        Assert.Equal(44UL, (await Next()).Pong.Seq);
    }

    [Fact]
    public async Task GitPolicyDenialRetainsOnlyRuleAndFingerprintOnReplay()
    {
        var frame = Calls.Execute("git-op", "git.push", new { url = "https://localhost/private-marker", branch = "main" });
        _engine.Receive(frame);
        var response = await Next();
        Assert.Equal("node.egress_policy_blocked", response.Receipt.ErrorCode);
        Assert.False(response.Receipt.HasExitCode);
        var denial = Assert.Single(response.Receipt.EgressDenials);
        Assert.Equal("loopback_blocked", denial.Rule);
        Assert.Equal(12, denial.HostFingerprint.Length);
        Assert.Equal(443u, denial.Port);
        Assert.False(denial.Proxy);
        Assert.DoesNotContain("private-marker", response.ToString());
        _engine.Receive(Calls.Ack(response));
        await _engine.DisposeAsync();
        await InitializeAsync();
        _engine.Receive(frame);
        Assert.Equal(response, await Next());
    }

    [Fact]
    public async Task DuplicateWriteAcrossAckAndRestartCannotOverwriteNewContent()
    {
        var frame = Calls.Execute("x", "file.write", new { path = "a", data = "first" });
        _engine.Receive(ControlFrame.Parser.ParseFrom(frame.ToByteArray()));
        _engine.Receive(frame);
        var response = await Next();
        Assert.Equal(Status.Completed, response.Receipt.Status);
        _engine.Receive(Calls.Ack(response));
        await File.WriteAllTextAsync(Slot.Resolve("a"), "second");
        await _engine.DisposeAsync();
        await InitializeAsync();
        Assert.True(File.Exists(Path.Combine(_dir, "node-ops.sqlite")));
        _engine.Receive(frame);
        Assert.Equal(response, await Next());
        Assert.Equal("second", File.ReadAllText(Slot.Resolve("a")));
        Assert.Throws<InvalidDataException>(() => _engine.Receive(Calls.Execute("x", "file.write", new { path = "b", data = "other" })));
    }

    [Fact]
    public void CrashAfterReservationCreatesUncertainReceipt()
    {
        using var dir = new NodeHome(Path.Combine(_dir, "crash"));
        using (var db = new OperationJournal(dir.Root, TimeProvider.System))
            db.Reserve(Calls.Execute("o", "git.commit", new { message = "x" }).Execute);
        using var reopened = new OperationJournal(dir.Root, TimeProvider.System);
        Assert.Equal("node.interrupted", reopened.Find("o")!.ErrorCode);
    }

    [Fact]
    public async Task ResumeAfterLostAckSkipsFirstChunkAndRejectsStaleGeneration()
    {
        File.WriteAllText(Slot.Resolve("large"), new string('a', 20000));
        _engine.Receive(Calls.Execute("op", "file.read", new { path = "large" }));
        var first = await Next();
        Assert.Equal(1UL, first.Output.Seq);
        _engine.Connect(Calls.Welcome(2));
        Assert.Throws<InvalidDataException>(() => _engine.Receive(Calls.Ack(first)));
        _engine.Receive(new() { Generation = 2, Resume = new() { OpId = "op", AfterSeq = 1 } });
        var last = await Next();
        Assert.Equal(2UL, last.Output.Seq);
        Assert.Equal(20000, last.Output.Data.Length + first.Output.Data.Length);
        _engine.Receive(Calls.Ack(last));
        Assert.Equal(2UL, (await Next()).Receipt.LastSeq);
    }

    [Fact]
    public async Task LostReceiptAckReplaysEvenAfterManyReconnects()
    {
        for (ulong n = 1; n <= 70; n++)
        {
            var frame = Calls.Execute(n.ToString(), "invalid", new { });
            frame.Generation = n;
            _engine.Receive(frame);
            Assert.Equal(Status.Failed, (await Next()).Receipt.Status);
            _engine.Connect(Calls.Welcome(n + 1));
        }
        _engine.Receive(new() { Generation = 71, Resume = new() { OpId = "70" } });
        Assert.Equal("invalid_request", (await Next()).Receipt.ErrorCode);
    }

    [Fact]
    public async Task NodeRestartDoesNotInventOrPersistMissingOutput()
    {
        File.WriteAllText(Slot.Resolve("result"), "volatile-output");
        _engine.Receive(Calls.Execute("read", "file.read", new { path = "result" }));
        Assert.Equal("volatile-output", (await Next()).Output.Data.ToStringUtf8());
        await _engine.DisposeAsync();
        File.Delete(Slot.Resolve("result"));
        await InitializeAsync();
        _engine.Receive(new() { Generation = 1, Resume = new() { OpId = "read" } });
        var receipt = (await Next()).Receipt;
        Assert.Equal(Status.Failed, receipt.Status);
        Assert.Equal("node.output_unavailable", receipt.ErrorCode);
        Assert.Equal(0UL, receipt.LastSeq);
    }

    [Fact]
    public void RepositoryDiscoveryStopsAtSlot()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".git"));
        Assert.Throws<DirectoryNotFoundException>(() => Slot.Repository("."));
        if (OperatingSystem.IsWindows()) Assert.Throws<UnauthorizedAccessException>(() => Slot.Resolve("CON.txt"));
    }

    [Fact]
    public async Task BadHashAndExpiredLeaseNeverWrite()
    {
        var frame = Calls.Execute("x", "file.write", new { path = "a", data = "bad" });
        var tampered = frame.Clone();
        tampered.Execute.Payload = ByteString.Empty;
        Assert.Throws<InvalidDataException>(() => _engine.Receive(tampered));
        _engine.Receive(Calls.Grant(-1));
        Assert.Empty(_engine.Heartbeat().Heartbeat.ActiveLeases);
        _engine.Receive(frame);
        Assert.Equal("node.lease_invalid", (await Next()).Receipt.ErrorCode);
        Assert.False(File.Exists(Slot.Resolve("a")));
    }

    [Theory]
    [InlineData("fence")]
    [InlineData("cancel")]
    [InlineData("revoke")]
    [InlineData("expiry")]
    [InlineData("timeout")]
    public async Task RunningCommandStopsEvenIfConnectionGoesAway(string mode)
    {
        var command = OperatingSystem.IsWindows() ? "echo ready & ping -n 60 127.0.0.1 > nul" : "echo ready; sleep 60";
        _engine.Receive(Calls.Execute("x", "run_command", new { command, timeoutMs = mode == "timeout" ? 3000 : 60000 }));
        var ready = await Next();
        Assert.Contains("ready", ready.Output.Data.ToStringUtf8());
        _engine.Receive(Calls.Ack(ready));
        Assert.Equal(1u, _engine.Heartbeat().Heartbeat.ActiveRuns);
        if (mode == "cancel") _engine.Receive(new() { Generation = 1, Cancel = new() { OpId = "x" } });
        if (mode == "fence") _engine.Receive(new() { Generation = 1, Lease = new() { Lease = Calls.Lease, Fenced = true } });
        if (mode == "revoke")
        {
            await _engine.RevokeAsync();
            Assert.Empty(_engine.Heartbeat().Heartbeat.ActiveLeases);
        }
        if (mode == "expiry") _engine.Receive(Calls.Grant(150));
        var result = await Next();
        Assert.Equal(mode == "timeout" ? "node.timeout" : "node.cancelled", result.Receipt.ErrorCode);
        Assert.Equal(0u, _engine.Heartbeat().Heartbeat.ActiveRuns);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    [InlineData(@"..\outside")]
    [InlineData("d:relative")]
    [InlineData("file:stream")]
    [InlineData("/absolute")]
    [InlineData(".git/hooks/pre-commit")]
    public void JailRejectsUnsafePaths(string path) =>
        Assert.Throws<UnauthorizedAccessException>(() => Slot.Resolve(path));

    [Fact]
    public async Task ListAndGlobAreSlotRelativeAndWritesBounded()
    {
        var space = Slot;
        await space.WriteAsync("sub/ok.txt", "ok"u8.ToArray(), default);
        Assert.Equal(["sub"], space.List(".", null, default));
        Assert.Equal(["sub/ok.txt"], space.List(".", "*.txt", default));
        Assert.Equal("ok", Encoding.UTF8.GetString(await space.ReadAsync("sub/ok.txt", default)));
        await Assert.ThrowsAsync<LimitException>(() => space.WriteAsync("big", new byte[Workspace.MaxFile + 1], default));
        var other = Calls.Lease;
        other.SlotId = "two";
        Assert.Empty(new Workspace(_dir, other).List(".", null, default));
    }

    [Theory]
    [InlineData("file.read")]
    [InlineData("file.write")]
    [InlineData("file.grep")]
    public async Task HardLinkDeniedByOpenedHandle(string tool)
    {
        var original = Path.Combine(_dir, "outside");
        await File.WriteAllTextAsync(original, "original");
        var link = Slot.Resolve("linked");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/ln",
            Arguments = OperatingSystem.IsWindows() ? $"/d /c mklink /H \"{link}\" \"{original}\"" : $"\"{original}\" \"{link}\"",
            CreateNoWindow = true, UseShellExecute = false
        })!;
        await process.WaitForExitAsync(_timeout.Token);
        Assert.Equal(0, process.ExitCode);
        _engine.Receive(Calls.Execute("linked", tool, new { path = tool == "file.grep" ? "." : "linked",
            pattern = "original", data = "changed" }));
        var result = await Next();
        Assert.Null(result.Output);
        Assert.Equal("node.hardlink_denied", result.Receipt.ErrorCode);
        Assert.Contains("硬链接", result.Receipt.ErrorDetail);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("original", File.ReadAllText(link));
    }

    [Fact]
    public async Task CheckedDirectoryCannotBeRedirectedBetweenLookupAndIo()
    {
        var slot = Slot;
        await slot.WriteAsync("sub/item", "ok"u8.ToArray(), default);
        var sub = slot.Resolve("sub");
        var moved = slot.Resolve("moved");
        using var pinned = new SlotDirectory(_dir, sub);
        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(sub, moved));
            return;
        }
        Directory.Move(sub, moved);
        Directory.CreateSymbolicLink(sub, _dir);
        try
        {
            await pinned.ReplaceAsync("item", "changed"u8.ToArray(), default);
            Assert.False(File.Exists(Path.Combine(_dir, "item")));
            Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(moved, "item")));
            Assert.Throws<UnauthorizedAccessException>(() => new SlotDirectory(_dir, sub));
        }
        finally { Directory.Delete(sub); }
    }

    [Fact]
    public async Task GrepUsesBoundedRegexAndDoesNotClaimUnscannedFiles()
    {
        var slot = Slot;
        await slot.WriteAsync("document.txt", "one\ntwo\n"u8.ToArray(), default);
        _engine.Receive(Calls.Execute("lines", "file.grep", new { pattern = "^two$" }));
        var output = await Next();
        var match = Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(output.Output.Data.Span)!);
        Assert.Equal("document.txt", match.GetProperty("path").GetString());
        Assert.Equal(2, match.GetProperty("line").GetInt32());
        _engine.Receive(Calls.Ack(output));
        Assert.Equal(Status.Completed, (await Next()).Receipt.Status);
        await slot.WriteAsync("document.txt", Encoding.UTF8.GetBytes(new string('a', 100000) + "!"), default);
        Assert.Equal("[]", Encoding.UTF8.GetString(await NodeGrep.SearchAsync(slot, ".", "^(a+)+$", _timeout.Token)));
        await Assert.ThrowsAsync<InvalidDataException>(() => NodeGrep.SearchAsync(slot, ".", @"(x)\1", default));
        await Assert.ThrowsAsync<LimitException>(() => slot.ReadAsync("document.txt", default, 10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NodeGrep.SearchAsync(slot, ".", "x", new CancellationToken(true)));
    }

    [Fact]
    public async Task GrepStopsBeforeReadingBeyondSixtyFourMiB()
    {
        var slot = Slot;
        for (int i = 0; i < 65; i++)
        {
            using var file = File.Create(slot.Resolve(i.ToString()));
            file.SetLength(Workspace.MaxFile);
        }
        await Assert.ThrowsAsync<LimitException>(() => NodeGrep.SearchAsync(slot, ".", "nothing", _timeout.Token));
    }

    [Fact]
    public void SearchRejectsMoreThanTwoThousandFiles()
    {
        var slot = Slot;
        var root = slot.Resolve(".");
        for (int i = 0; i < 2001; i++) File.WriteAllBytes(Path.Combine(root, i.ToString()), []);
        Assert.Throws<LimitException>(() => slot.List(".", "*.missing", _timeout.Token));
    }

    [Fact]
    public async Task JunctionIsNotTraversable()
    {
        var link = Slot.Resolve("link");
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/d", "/c", "mklink", "/J", link, _dir }, CreateNoWindow = true, UseShellExecute = false
            })!;
            await process.WaitForExitAsync(_timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, _dir);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Slot.Resolve("link/test"));
            Assert.Empty(Slot.List(".", "*", default));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task DeniedRemoteReturnsStableError()
    {
        _engine.Receive(Calls.Execute("x", "git.push", new { url = "https://169.254.169.254/r", branch = "agent/test" }));
        Assert.Equal("node.egress_policy_blocked", (await Next()).Receipt.ErrorCode);
    }
}
