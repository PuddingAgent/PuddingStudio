using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Pudding.TestCommon;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control.Tests;

[Trait("Component", "PuddingNode.Control")]
public sealed partial class ControlTests : IDisposable
{
    private sealed class NodeTestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public long Milliseconds;
        public override long GetTimestamp() => Milliseconds;
        public override long TimestampFrequency => 1000;
    }

    private readonly NodeTestClock _clock = new();
    private readonly string _db = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".sqlite");
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(15));
    private CancellationToken Ct => _limit.Token;
    private NodeControl Open() => new(_db, _clock, NullLogger<NodeControl>.Instance,
        new("127.0.0.1", 8300, "plain", allowPlain: true));
    private static Wire.JoinRequest Request(NodeControl control) => new()
    {
        Token = ByteString.CopyFrom(control.Invite("w").Token), HardwareFingerprint = "test"
    };
    private static string Pair(NodeControl control) => "Bearer " + control.Join(Request(control)).NodeToken.ToBase64();
    private static Wire.Hello Hello() => new() { Version = 1, Facts = { new Wire.Capability { Key = "os", Value = "linux" } } };
    private ExecutionCall Call() => new(OperationId.New(), _clock.Now.AddMinutes(1));

    [Theory]
    [InlineData("node.param_unsupported", "node.param_unsupported")]
    [InlineData("node.not_found", "node.not_found")]
    [InlineData("node.invalid\nprivate detail", "node.execution_failed")]
    [InlineData(null, "node.execution_failed")]
    public void FailureCodeDoesNotExposeFreeFormReceiptText(string? source, string expected)
    {
        var result = new RemoteResult([], [], new(OperationId.New(), OperationState.Failed, 0, null, source));
        Assert.Equal(expected, result.FailureCode);
    }

    private static Wire.Hello ProbingHello() => new()
    {
        Version = 1, SupportsProbes = true, Facts =
        {
            new Wire.Capability { Key = "os", Value = "linux" },
            new Wire.Capability { Key = "daemon.version", Value = "1.2.3" },
            new Wire.Capability { Key = "cli.codex", Value = "true" }
        }
    };

    [Fact]
    public async Task ShellsAreDisplayOnlyAndReprobeReplacesThem()
    {
        using var control = Open();
        var hello = ProbingHello();
        hello.ToolProtocolVersion = 1;
        hello.SupportedTools.Add("file.grep");
        hello.ProbeKeys.Add(new[] { "shell.sh", "tool.rg", "custom" });
        var link = control.Connect(Pair(control), hello);
        var row = control.Detail("w", link.Id)!;
        Assert.Equal("true", row.Capabilities["shell.sh"]);
        Assert.Equal("true", row.Capabilities["tool.rg"]);
        Assert.DoesNotContain("custom", row.Capabilities.Keys);
        Assert.Equal("os", Assert.Single(link.Capabilities).Key);
        await link.ReadAsync(Ct);
        await link.ReadAsync(Ct);
        var refresh = control.ReprobeAsync("w", link.Id, Ct);
        var seq = (await link.ReadAsync(Ct)).Reprobe.Seq;
        Assert.True(control.Receive(link, new() { Generation = link.Generation,
            Capabilities = new() { Seq = seq, ProbeKeys = { "shell.bash" }, SupportedTools = { "file.list" } } }));
        Assert.Equal("shell.bash", Assert.Single(await refresh).Key);
        Assert.Equal("file.list", Assert.Single(link.SupportedTools));
        Assert.Equal("shell.bash", Assert.Single(control.Detail("w", link.Id)!.Capabilities).Key);
    }

    [Fact]
    public async Task UnsupportedToolDoesNotSendEvenALeaseOrReserveTheId()
    {
        using var control = Open();
        var link = control.Connect(Pair(control), Hello());
        control.BindNew("w", "agent", link.Id);
        var remote = control.Resolve("w", "agent")!;
        var call = Call();
        var error = await Assert.ThrowsAsync<NodeUnavailableException>(() =>
            remote.InvokeAsync(call, "file.grep", new { }, Ct));
        Assert.Equal("node.tool_unsupported", error.ErrorCode);
        await remote.Shell.RunAsync(call, "echo hello", ".", Ct);
        Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await link.ReadAsync(Ct)).Lease);
        Assert.Equal("run_command", Wire.ToolCall.Parser.ParseFrom((await link.ReadAsync(Ct)).Execute.Payload).Tool);
    }

    [Fact]
    public async Task HeartbeatKeepsOnlySixtySamplesAndNeverExpandsSchedulingPolicy()
    {
        using var control = Open();
        var bearer = Pair(control);
        var link = control.Connect(bearer, ProbingHello());
        var id = link.Id;
        Assert.Null(control.Detail("other", id));
        Assert.Equal("1.2.3", control.Detail("w", id)!.DaemonVersion);
        await link.ReadAsync(Ct);
        var seq = (await link.ReadAsync(Ct)).Ping.Seq;
        _clock.Milliseconds += 25;
        Assert.True(control.Receive(link, new() { Generation = link.Generation, Pong = new() { Seq = seq } }));
        var beat = new Wire.NodeFrame { Generation = link.Generation, Heartbeat = new() { Metrics = new()
        {
            DiskTotalBytes = 400, RootDiskFreeBytes = 0, RootDiskTotalBytes = 10,
            CpuCores = 8, CpuPercent = 57.2, MemAvailableBytes = 7, MemTotalBytes = 24, DaemonVersion = "1.2.3"
        } } };
        for (int i = 0; i < 65; ++i)
        {
            beat.Heartbeat.Metrics.DiskFreeBytes = i;
            Assert.True(control.Receive(link, beat));
        }
        var row = Assert.Single(control.List("w"));
        Assert.Equal(25, row.RttMs);
        Assert.Null(row.HeartbeatHistory);
        Assert.Equal(new NodeMetricsView(64, 400, 0, 10, 7, 24, 57.2, 8, "1.2.3"), row.Metrics);
        var history = control.Detail("w", id)!.HeartbeatHistory!;
        Assert.Equal(60, history.Count);
        Assert.Equal(5L, history[0].Metrics!.DiskFreeBytes);
        Assert.Equal(25, history[^1].RttMs);
        Assert.Equal(link.Generation, history[^1].Generation);
        Assert.Equal("os", Assert.Single(link.Capabilities).Key);
        Assert.All(NodeRegistration.Policy("w").AllowedCapabilities, c =>
            Assert.Contains(c.Key, new[] { "os", "arch", "shell", "git" }));

        var old = control.Connect(bearer, Hello());
        Assert.Null(control.Detail("w", id)!.Metrics);
        Assert.True(control.Receive(old, new() { Generation = old.Generation, Heartbeat = new() }));
        var legacy = control.Detail("w", id)!;
        Assert.Null(legacy.RttMs);
        Assert.Null(legacy.DaemonVersion);
        Assert.Null(legacy.HeartbeatHistory![^1].Metrics);
        await Assert.ThrowsAsync<NodeUnavailableException>(() => control.ReprobeAsync("w", id, Ct));
        await Assert.ThrowsAsync<NodeUnavailableException>(() => control.PingAsync("w", id, Ct));
    }

    [Fact]
    public void InvalidDisplayMetricsDoNotLeakOrBreakJson()
    {
        var metrics = NodeMetricsView.From(new()
        {
            DiskFreeBytes = -1, CpuPercent = double.NaN, MemAvailableBytes = 10, MemTotalBytes = 9,
            DaemonVersion = "private-fact", CpuCores = uint.MaxValue
        });
        Assert.Equal(new NodeMetricsView(null, null, null, null, null, 9, null, null, null), metrics);
        Assert.DoesNotContain("private-fact", JsonSerializer.Serialize(metrics));
    }

    [Fact]
    public async Task ManualPingAndReprobeMatchRequestReplaceFactsAndRespectCooldownAcrossReconnect()
    {
        using var control = Open();
        var bearer = Pair(control);
        var link = control.Connect(bearer, ProbingHello());
        var id = link.Id;
        await link.ReadAsync(Ct);
        var first = (await link.ReadAsync(Ct)).Ping.Seq;
        Assert.True(control.Receive(link, new() { Generation = link.Generation, Pong = new() { Seq = first } }));
        await Assert.ThrowsAsync<NodeUnavailableException>(() => control.PingAsync("other", id, Ct));
        await Assert.ThrowsAsync<NodeUnavailableException>(() => control.ReprobeAsync("other", id, Ct));
        var ping = control.PingAsync("w", id, Ct);
        var next = (await link.ReadAsync(Ct)).Ping.Seq;
        _clock.Milliseconds += 46;
        Assert.True(control.Receive(link, new() { Generation = link.Generation, Pong = new() { Seq = next } }));
        Assert.Equal(46, await ping);
        var request = control.ReprobeAsync("w", id, Ct);
        var seq = (await link.ReadAsync(Ct)).Reprobe.Seq;
        await Assert.ThrowsAsync<ReprobeLimitedException>(() => control.ReprobeAsync("w", id, Ct));
        Wire.NodeFrame Reply(ulong number) => new()
        {
            Generation = link.Generation, Capabilities = new() { Seq = number, Facts =
            {
                new Wire.Capability { Key = "cli.agy", Value = "true" },
                new Wire.Capability { Key = "git", Value = "true" },
                new Wire.Capability { Key = "daemon.version", Value = "2.0" },
                new Wire.Capability { Key = "disk_free_bytes", Value = "100" },
                new Wire.Capability { Key = "private", Value = "private-fact" }
            } }
        };
        Assert.True(control.Receive(link, Reply(seq + 1)));
        Assert.False(request.IsCompleted);
        Assert.Contains("cli.codex", control.Detail("w", id)!.Capabilities.Keys);
        var heartbeat = control.Detail("w", id)!.LastHeartbeat;
        _clock.Now = _clock.Now.AddSeconds(1);
        Assert.True(control.Receive(link, Reply(seq)));
        var result = await request;
        Assert.Equal(["cli.agy", "daemon.version", "git"], result.Keys.Order());
        Assert.Equal("git", Assert.Single(link.Capabilities).Key);
        var row = control.Detail("w", id)!;
        Assert.Equal(heartbeat, row.LastHeartbeat);
        Assert.Equal(result, row.Capabilities);
        Assert.Equal("2.0", row.DaemonVersion);
        var unsolicited = Reply(seq);
        unsolicited.Capabilities.Facts.Clear();
        Assert.True(control.Receive(link, unsolicited));
        Assert.Equal(result, control.Detail("w", id)!.Capabilities);
        var current = control.Connect(bearer, ProbingHello());
        _clock.Milliseconds += 29999;
        var tooEarly = control.ReprobeAsync("w", id, Ct);
        Assert.True(tooEarly.IsFaulted);
        await Assert.ThrowsAsync<ReprobeLimitedException>(() => tooEarly);
        _clock.Milliseconds++;
        var after = control.ReprobeAsync("w", id, Ct);
        Assert.False(after.IsCompleted);
        control.Disconnect(current);
        await Assert.ThrowsAsync<NodeUnavailableException>(() => after);
    }

    [Fact]
    public void ComponentHasNoHostDependencies()
    {
        var closure = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingNode.Control", GetType().Assembly);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(closure,
            ["PuddingHost", "PuddingPlatform", "PuddingRuntime", "PuddingAgent", "PuddingDesktop", "Microsoft.Build", "Microsoft.CodeAnalysis"]));
    }

    [Theory]
    [InlineData("0.0.0.0", 8300)]
    [InlineData("::", 8300)]
    [InlineData("8.8.8.8", 8300)]
    [InlineData("192.168.1.5", 8199)]
    [InlineData("127.0.0.1", 8200)]
    public void ListenerRejectsUnsafeBindings(string address, int port) =>
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(address, port));

    [Fact]
    public void PairingIsSingleUseAndExpires()
    {
        using var control = Open();
        var first = Request(control);
        Assert.Equal(32, control.Join(first).NodeToken.Length);
        Assert.Throws<UnauthorizedAccessException>(() => control.Join(first));
        var stale = Request(control);
        _clock.Now = _clock.Now.AddMinutes(15);
        Assert.Throws<UnauthorizedAccessException>(() => control.Join(stale));
        Assert.Throws<UnauthorizedAccessException>(() => control.Connect("Bearer " + first.Token.ToBase64(), Hello()));
        Assert.Single(control.List("w"));
        Assert.Empty(control.List("other"));
    }

    [Fact]
    public void OnlyRecognizedDisplayFactsAreStoredAndReturnedEvenForOldRows()
    {
        using var control = Open();
        var hello = Hello();
        hello.Facts.Add(new Wire.Capability { Key = "tool.git.version", Value = "2.51.0" });
        hello.Facts.Add(new Wire.Capability { Key = "credential", Value = "private-fact" });
        hello.Facts.Add(new Wire.Capability { Key = "shell", Value = "private-fact" });
        hello.Facts.Add(new Wire.Capability { Key = "cli.codex.version", Value = "1.0-private-fact" });
        control.Connect(Pair(control), hello);
        var node = Assert.Single(control.List("w"));
        Assert.Equal("linux", node.Os);
        Assert.Equal("2.51.0", node.Capabilities["tool.git.version"]);
        Assert.Equal(2, node.Capabilities.Count);

        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT facts FROM nodes";
        Assert.DoesNotContain("private-fact", Assert.IsType<string>(cmd.ExecuteScalar()));
        cmd.CommandText = """UPDATE nodes SET facts='{"os":"private-fact","token":"private-fact","arch":"arm64"}'""";
        cmd.ExecuteNonQuery();
        var old = Assert.Single(control.List("w"));
        Assert.Null(old.Os);
        Assert.Equal("arm64", Assert.Single(old.Capabilities).Value);
    }

    [Fact]
    public void ManagementAuditSurvivesRestartAndCanBeQueriedByWorkspace()
    {
        var node = Guid.NewGuid().ToString("D");
        using (var control = Open())
        {
            control.AuditManagement("operator", "w", "override", node, null, "task1", 409);
            control.AuditManagement("operator", "other", "pair", null, null, null, 200);
        }
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT at_ms, actor, action, node, agent, task, status FROM node_management_audit WHERE workspace='w'";
        using var rows = cmd.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(_clock.Now.ToUnixTimeMilliseconds(), rows.GetInt64(0));
        Assert.Equal("operator", rows.GetString(1));
        Assert.Equal("override", rows.GetString(2));
        Assert.Equal(node, rows.GetString(3));
        Assert.True(rows.IsDBNull(4));
        Assert.Equal("task1", rows.GetString(5));
        Assert.Equal(409, rows.GetInt32(6));
        Assert.False(rows.Read());
    }

    [Fact]
    public void PersistentRegistryFencesOldGenerationAndRevokedCredentials()
    {
        string bearer;
        ulong generation;
        using (var control = Open())
        {
            bearer = Pair(control);
            var link = control.Connect(bearer, Hello());
            generation = link.Generation;
            control.Rename("w", link.Id, "ASUS");
            Assert.Throws<NodeUnavailableException>(() => control.Revoke("other", link.Id));
            control.BindNew("w", "agent", link.Id);
            control.Drain("w", link.Id, true);
            Assert.Equal("node.busy", Assert.Throws<NodeUnavailableException>(() => control.Resolve("w", "agent")).ErrorCode);
            Assert.True(control.Receive(link, new() { Generation = generation, Heartbeat = new() }));
        }
        Assert.DoesNotContain(bearer[7..], System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(_db)));
        using (var control = Open())
        {
            var row = Assert.Single(control.List("w"));
            Assert.Equal("ASUS", row.Name);
            Assert.Equal("linux", row.Os);
            Assert.Equal("agent", row.AgentId);
            Assert.NotNull(row.LastHeartbeat);
            Assert.Equal("Draining", row.State);
            var link = control.Connect(bearer, Hello());
            Assert.True(link.Generation > generation);
            control.Drain("w", link.Id, false);
            Assert.NotNull(control.Resolve("w", "agent"));
            control.Revoke("w", link.Id);
            Assert.True(link.Closed.IsCancellationRequested);
            Assert.Throws<UnauthorizedAccessException>(() => control.Connect(bearer, Hello()));
        }
        using var again = Open();
        Assert.Throws<UnauthorizedAccessException>(() => again.Connect(bearer, Hello()));
        Assert.Equal("node.revoked", Assert.Throws<NodeUnavailableException>(() => again.Resolve("w", "agent")).ErrorCode);
    }

    [Fact]
    public async Task ExplicitOverridesDoNotMigrateExistingAgentsAndBusyNodesAreExcluded()
    {
        using var control = Open();
        var a = control.Connect(Pair(control), Hello());
        var b = control.Connect(Pair(control), Hello());
        Assert.Null(control.Resolve("w", "old"));
        await Assert.ThrowsAsync<NodeUnavailableException>(() => control.RebindAsync("w", "old", a.Id, _ => Task.FromResult(false), Ct));
        control.BindNew("w", "new", a.Id);
        Assert.Equal("node.busy", Assert.Throws<NodeUnavailableException>(() => control.BindNew("w", "other", a.Id)).ErrorCode);
        Assert.False(control.List("w").Single(n => n.NodeId == a.Id.ToString()).Selectable);
        control.SetTaskOverride("w", "t", "new", b.Id);
        Assert.Equal(b.Id, control.Resolve("w", "new", "t")!.Lease.PrimaryNodeId);
        Assert.Equal(a.Id, control.Resolve("w", "new")!.Lease.PrimaryNodeId);
        control.Disconnect(b);
        Assert.Equal("node.offline", Assert.Throws<NodeUnavailableException>(() => control.Resolve("w", "new", "t")).ErrorCode);
        control.SetTaskOverride("w", "t", "new", null);
        Assert.Equal(a.Id, control.Resolve("w", "new", "t")!.Lease.PrimaryNodeId);
        Assert.Null(control.Resolve("w", "old"));
    }

    [Fact]
    public void ForceUnbindRequiresLostSourceAndPreservesOtherBindings()
    {
        using var control = Open();
        var bearer = Pair(control);
        var link = control.Connect(bearer, Hello());
        control.BindNew("w", "agent", link.Id);
        control.SetTaskOverride("w", "task", "agent", link.Id);
        ForceUnbindResult Attempt() => control.TryForceUnbind("w", "agent", "operator", Ct);

        Assert.False(control.TryForceUnbind("other", "agent", "operator", Ct).Released);
        Assert.False(control.TryForceUnbind("w", "other", "operator", Ct).Released);
        Assert.False(Attempt().Released);
        control.Drain("w", link.Id, true);
        Assert.False(Attempt().Released);
        control.Drain("w", link.Id, false);
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.Equal(new ForceUnbindResult(link.Id.ToString(), NodeState.Suspect, false), Attempt());
        control.Disconnect(link);
        control.Connect(bearer, Hello());
        Assert.False(Attempt().Released);
        Assert.Equal(link.Id.ToString(), control.Binding("w", "agent"));

        _clock.Now = _clock.Now.AddMinutes(6);
        Assert.Equal(new ForceUnbindResult(link.Id.ToString(), NodeState.Fenced, true), Attempt());
        Assert.Null(control.Resolve("w", "agent"));
        Assert.Equal(link.Id.ToString(), control.TaskOverride("w", "task"));
        Assert.False(Attempt().Released);
        control.Connect(bearer, Hello());
        control.BindNew("w", "other", link.Id);
        Assert.Equal("other", Assert.Single(control.List("w")).AgentId);
    }

    [Fact]
    public void ForceUnbindRollsBackIfTheAuditCannotBeWritten()
    {
        using var control = Open();
        var link = control.Connect(Pair(control), Hello());
        control.BindNew("w", "agent", link.Id);
        control.Disconnect(link);
        using var db = new SqliteConnection($"Data Source={_db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER reject_audit BEFORE INSERT ON node_management_audit
            BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;
            """;
        cmd.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => control.TryForceUnbind("w", "agent", "operator", Ct));
        Assert.Equal(link.Id.ToString(), control.Binding("w", "agent"));
        Assert.Equal("agent", Assert.Single(control.List("w")).AgentId);
    }

    [Fact]
    public async Task DecisionMadeOfflineWaitsForSameNodeAndFollowsResume()
    {
        using var control = Open();
        var bearer = Pair(control);
        var link = control.Connect(bearer, Hello());
        control.BindNew("w", "a", link.Id);
        var remote = control.Resolve("w", "a")!;
        var sending = remote.StartCli(Call(), "send", new { handle = "x" }, Ct);
        control.Disconnect(link);
        var answer = Call();
        var writing = remote.ReplyCliAsync(sending.OperationId, answer, new { handle = "x" }, Ct);
        Assert.False(writing.IsCompleted);
        var next = control.Connect(bearer, Hello());
        Assert.NotNull((await next.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await next.ReadAsync(Ct)).Lease);
        Assert.Equal(sending.OperationId.Value, (await next.ReadAsync(Ct)).Resume.OpId);
        Assert.NotNull((await next.ReadAsync(Ct)).Lease);
        Assert.Equal(answer.OperationId.Value, (await next.ReadAsync(Ct)).Execute.OpId);
        Assert.Equal(answer.OperationId, (await writing).OperationId);
    }

    [Fact]
    public async Task RestartRestoresCliCursorEvenWhenAckWasLostAndTerminalSurvivesSecondRestart()
    {
        var call = Call();
        string bearer;
        Wire.ExecuteCommand execute;
        using (var control = Open())
        {
            bearer = Pair(control);
            var original = control.Connect(bearer, Hello());
            control.BindNew("w", "a", original.Id);
            control.Resolve("w", "a")!.StartCli(call, "send", new { handle = "test" }, Ct);
            Assert.NotNull((await original.ReadAsync(Ct)).HelloAck);
            Assert.NotNull((await original.ReadAsync(Ct)).Lease);
            execute = (await original.ReadAsync(Ct)).Execute;
            Assert.True(control.Receive(original, new() { Generation = original.Generation, Output = new()
                { OpId = execute.OpId, Seq = 1, Kind = Wire.OutputKind.CliEvent, Data = ByteString.CopyFromUtf8("A") } }));
            // Drop the pending ACK and destroy the entire controller.
        }
        using (var core = Open())
        {
            var link = core.Connect(bearer, Hello());
            Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
            Assert.NotNull((await link.ReadAsync(Ct)).Lease);
            var resume = (await link.ReadAsync(Ct)).Resume;
            Assert.Equal(execute.OpId, resume.OpId);
            Assert.Equal(1ul, resume.AfterSeq);
            var op = core.Resolve("w", "a")!.FindCli(call.OperationId)!;
            Assert.Throws<NodeUnavailableException>(() => core.Resolve("w", "a", "other")!.FindCli(call.OperationId));
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Output = new()
                { OpId = execute.OpId, Seq = 2, Kind = Wire.OutputKind.CliEvent, Data = ByteString.CopyFromUtf8("B") } }));
            Assert.Equal(2ul, (await link.ReadAsync(Ct)).Ack.ThroughSeq);
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Receipt = new()
                { OpId = execute.OpId, Status = Wire.Status.Completed, LastSeq = 2, PayloadHash = execute.PayloadHash } }));
            await foreach (var item in op.ReadAsync(1, Ct)) Assert.Equal(2ul, item.Sequence);
        }
        using var restarted = Open();
        restarted.Connect(bearer, Hello());
        var saved = restarted.Resolve("w", "a")!.FindCli(call.OperationId)!;
        var text = "";
        await foreach (var item in saved.ReadAsync(0, Ct)) text += System.Text.Encoding.UTF8.GetString(item.Data.Span);
        Assert.Equal("AB", text);
        Assert.Equal(OperationState.Completed, (await saved.WaitAsync(Ct)).State);
    }

    [Fact]
    public async Task CommandRestoresOrderedOutputAndReceiptAcrossTwoRestarts()
    {
        var call = Call();
        string bearer;
        Wire.ExecuteCommand execute;
        using (var core = Open())
        {
            bearer = Pair(core);
            var link = core.Connect(bearer, Hello());
            core.BindNew("w", "a", link.Id);
            var remote = core.Resolve("w", "a", "t")!;
            await remote.Shell.RunAsync(call, "build", ".", Ct);
            Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
            Assert.NotNull((await link.ReadAsync(Ct)).Lease);
            execute = (await link.ReadAsync(Ct)).Execute;
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Output = new()
                { OpId = execute.OpId, Seq = 1, Kind = Wire.OutputKind.Stdout, Data = ByteString.CopyFromUtf8("A") } }));
            Assert.Equal(1ul, (await link.ReadAsync(Ct)).Ack.ThroughSeq);
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Output = new()
                { OpId = execute.OpId, Seq = 2, Kind = Wire.OutputKind.Stderr, Data = ByteString.CopyFromUtf8("B") } }));
            // Lose the second ACK. The consumer has read only the first chunk.
        }
        using (var core = Open())
        {
            var link = core.Connect(bearer, Hello());
            var remote = core.Resolve("w", "a", "t")!;
            var stream = await remote.Terminal.AttachAsync(call.OperationId, Ct);
            Assert.Same(stream, await remote.Shell.RunAsync(call, "build", ".", Ct));
            Assert.Throws<NodeUnavailableException>(() => remote.FindCli(call.OperationId));
            Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
            Assert.NotNull((await link.ReadAsync(Ct)).Lease);
            var resume = (await link.ReadAsync(Ct)).Resume;
            Assert.Equal(execute.OpId, resume.OpId);
            Assert.Equal(2ul, resume.AfterSeq);
            Assert.False(core.Receive(link, new() { Generation = link.Generation, Output = new()
                { OpId = execute.OpId, Seq = 4, Kind = Wire.OutputKind.Stdout } }));
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Output = new()
                { OpId = execute.OpId, Seq = 3, Kind = Wire.OutputKind.Stdout, Data = ByteString.CopyFromUtf8("C") } }));
            Assert.Equal(3ul, (await link.ReadAsync(Ct)).Ack.ThroughSeq);
            var receipt = new Wire.OperationReceipt { OpId = execute.OpId, Status = Wire.Status.Failed,
                PayloadHash = execute.PayloadHash, LastSeq = 3, ExitCode = 7, ErrorCode = "node.nonzero_exit" };
            Assert.True(core.Receive(link, new() { Generation = link.Generation, Receipt = receipt }));
            Assert.True((await link.ReadAsync(Ct)).Ack.FinalReceipt);
            var tail = await stream.ReadAsync(1, Ct).ToListAsync(Ct);
            Assert.Equal([2ul, 3ul], tail.Select(c => c.Sequence));
            Assert.Equal([OutputKind.Stderr, OutputKind.Stdout], tail.Select(c => c.Kind));
            Assert.Equal("BC", string.Concat(tail.Select(c => System.Text.Encoding.UTF8.GetString(c.Data.Span))));
        }
        _clock.Now = call.Deadline.AddMinutes(1);
        using var reopened = Open();
        var last = reopened.Connect(bearer, Hello());
        var owner = reopened.Resolve("w", "a", "t")!;
        var saved = await owner.Terminal.AttachAsync(call.OperationId, Ct);
        var replay = await owner.Shell.RunAsync(call with { Deadline = reopened.DeadlineFor(call.OperationId) }, "build", ".", Ct);
        Assert.Equal(new OperationReceipt(call.OperationId, OperationState.Failed, 3, 7, "node.nonzero_exit"),
            await replay.WaitAsync(Ct));
        Assert.Equal("ABC", string.Concat((await saved.ReadAsync(0, Ct).ToListAsync(Ct))
            .Select(c => System.Text.Encoding.UTF8.GetString(c.Data.Span))));
        await Assert.ThrowsAsync<NodeUnavailableException>(async () =>
            await reopened.Resolve("w", "a", "other")!.Terminal.AttachAsync(call.OperationId, Ct));
        await Assert.ThrowsAsync<NodeUnavailableException>(async () =>
            await owner.Shell.RunAsync(call with { Deadline = _clock.Now.AddMinutes(1) }, "changed", ".", Ct));
        Assert.NotNull((await last.ReadAsync(Ct)).HelloAck);
        Assert.False(last.ReadAsync(Ct).IsCompleted);
    }

    [Fact]
    public async Task CommandCheckpointWriteFailureDoesNotAdvanceOrAcknowledge()
    {
        using var core = Open();
        var bearer = Pair(core);
        var first = core.Connect(bearer, Hello());
        core.BindNew("w", "a", first.Id);
        var stream = await core.Resolve("w", "a")!.Shell.RunAsync(Call(), "build", ".", Ct);
        Assert.NotNull((await first.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await first.ReadAsync(Ct)).Lease);
        var execute = (await first.ReadAsync(Ct)).Execute;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _db, Pooling = false }.ToString());
        db.Open();
        using var fault = db.CreateCommand();
        fault.CommandText = """
            CREATE TRIGGER reject_output BEFORE INSERT ON cli_output BEGIN SELECT RAISE(ABORT,'output'); END;
            CREATE TRIGGER reject_receipt BEFORE UPDATE OF receipt ON cli_ops BEGIN SELECT RAISE(ABORT,'receipt'); END;
            """;
        fault.ExecuteNonQuery();
        var output = new Wire.NodeFrame { Generation = first.Generation, Output = new()
            { OpId = execute.OpId, Seq = 1, Kind = Wire.OutputKind.Stdout, Data = ByteString.CopyFromUtf8("row") } };
        Assert.Throws<SqliteException>(() => core.Receive(first, output));
        Assert.False(first.ReadAsync(Ct).IsCompleted);
        fault.CommandText = "DROP TRIGGER reject_output";
        fault.ExecuteNonQuery();
        var next = core.Connect(bearer, Hello());
        Assert.NotNull((await next.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await next.ReadAsync(Ct)).Lease);
        Assert.Equal(0ul, (await next.ReadAsync(Ct)).Resume.AfterSeq);
        output.Generation = next.Generation;
        Assert.True(core.Receive(next, output));
        Assert.Equal(1ul, (await next.ReadAsync(Ct)).Ack.ThroughSeq);
        var terminal = new Wire.NodeFrame { Generation = next.Generation, Receipt = new()
            { OpId = execute.OpId, Status = Wire.Status.Completed, LastSeq = 1, PayloadHash = execute.PayloadHash, ExitCode = 0 } };
        Assert.Throws<SqliteException>(() => core.Receive(next, terminal));
        Assert.False(stream.WaitAsync(Ct).IsCompleted);
        fault.CommandText = "DROP TRIGGER reject_receipt";
        fault.ExecuteNonQuery();
        Assert.True(core.Receive(next, terminal));
        Assert.True((await next.ReadAsync(Ct)).Ack.FinalReceipt);
        Assert.Equal(0, (await stream.WaitAsync(Ct)).ExitCode);
        Assert.Single(await stream.ReadAsync(0, Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task CommandWithoutAnyResponseOnlyResumesAndExpiresUnknown()
    {
        string bearer;
        var call = Call();
        using (var core = Open())
        {
            bearer = Pair(core);
            var link = core.Connect(bearer, Hello());
            core.BindNew("w", "a", link.Id);
            await core.Resolve("w", "a")!.Shell.RunAsync(call, "append", ".", Ct);
        }
        using (var core = Open())
        {
            var link = core.Connect(bearer, Hello());
            var remote = core.Resolve("w", "a")!;
            await remote.Shell.RunAsync(call, "append", ".", Ct);
            Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
            Assert.NotNull((await link.ReadAsync(Ct)).Lease);
            var frame = await link.ReadAsync(Ct);
            Assert.Null(frame.Execute);
            Assert.Equal(call.OperationId.Value, frame.Resume.OpId);
            Assert.Equal(0ul, frame.Resume.AfterSeq);
        }
        _clock.Now = call.Deadline.AddSeconds(1);
        using var expired = Open();
        var next = expired.Connect(bearer, Hello());
        var owner = expired.Resolve("w", "a")!;
        var result = await (await owner.Terminal.AttachAsync(call.OperationId, Ct)).WaitAsync(Ct);
        Assert.Equal(OperationState.Unknown, result.State);
        Assert.Null(result.ExitCode);
        await Assert.ThrowsAsync<NodeUnavailableException>(async () =>
            await owner.Shell.RunAsync(call with { Deadline = _clock.Now.AddMinutes(1) }, "append", ".", Ct));
        Assert.NotNull((await next.ReadAsync(Ct)).HelloAck);
        Assert.False(next.ReadAsync(Ct).IsCompleted);
    }

    [Fact]
    public async Task ReconnectResumesAfterAcknowledgedOutputAndNeverReexecutes()
    {
        using var control = Open();
        var bearer = Pair(control);
        var old = control.Connect(bearer, Hello());
        control.BindNew("w", "a", old.Id);
        var remote = control.Resolve("w", "a")!;
        var call = Call();
        var result = remote.InvokeAsync(call, "run_command", new { command = "run" }, Ct);
        Assert.NotNull((await old.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await old.ReadAsync(Ct)).Lease);
        var execute = (await old.ReadAsync(Ct)).Execute;
        Assert.True(control.Receive(old, new() { Generation = old.Generation, Output = new()
            { OpId = execute.OpId, Seq = 1, Kind = Wire.OutputKind.Stdout, Data = ByteString.CopyFromUtf8("A") } }));
        Assert.Equal(1ul, (await old.ReadAsync(Ct)).Ack.ThroughSeq);
        var current = control.Connect(bearer, Hello());
        Assert.True(old.Closed.IsCancellationRequested);
        control.Disconnect(old);
        Assert.False(control.Receive(old, new() { Generation = old.Generation, Heartbeat = new() }));
        Assert.NotNull((await current.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await current.ReadAsync(Ct)).Lease);
        var resume = (await current.ReadAsync(Ct)).Resume;
        Assert.Equal(execute.OpId, resume.OpId);
        Assert.Equal(1ul, resume.AfterSeq);
        Assert.True(control.Receive(current, new() { Generation = current.Generation, Receipt = new()
            { OpId = execute.OpId, Status = Wire.Status.Completed, LastSeq = 1, PayloadHash = execute.PayloadHash } }));
        Assert.Equal("A", (await result).Text);
        Assert.Null(Assert.Single(control.List("w")).RttMs); // Tool elapsed time is not network latency.
        await Assert.ThrowsAsync<NodeUnavailableException>(() => remote.InvokeAsync(call, "other", new { }, Ct));
    }

    [Fact]
    public async Task RealH2cLoopbackHandlesRemotePortsReceiptsAndRevocation()
    {
        using var control = Open();
        await using var host = NodeListener.Create(control, 0);
        await host.StartAsync(Ct);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = new Wire.NodeChannel.NodeChannelClient(channel);
        var request = Request(control);
        var reply = await client.JoinAsync(request, cancellationToken: Ct);
        var replay = await Assert.ThrowsAsync<RpcException>(async () => await client.JoinAsync(request, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, replay.StatusCode);
        var metadata = new Metadata { { "authorization", "Bearer " + reply.NodeToken.ToBase64() } };
        using var stream = client.Connect(metadata, cancellationToken: Ct);
        var incoming = stream.ResponseStream;
        var outgoing = stream.RequestStream;
        async Task<Wire.ControlFrame> Next()
        {
            Assert.True(await incoming.MoveNext(Ct));
            return incoming.Current;
        }
        await outgoing.WriteAsync(new() { Hello = Hello() }, Ct);
        var welcome = await Next();
        Assert.Equal(1u, welcome.HelloAck.Version);
        var generation = welcome.Generation;
        var id = new NodeId(Guid.Parse(Assert.Single(control.List("w")).NodeId));
        control.BindNew("w", "agent", id);
        IExecutionEnvironment remote = control.Resolve("w", "agent")!;
        async Task Reply(string expected, string result, string? property = null, string? value = null)
        {
            var lease = (await Next()).Lease;
            var execute = (await Next()).Execute;
            var call = Wire.ToolCall.Parser.ParseFrom(execute.Payload);
            Assert.Equal(lease.Lease, call.Lease);
            Assert.Equal(expected, call.Tool);
            if (property != null)
            {
                using var args = JsonDocument.Parse(call.Arguments.Memory);
                Assert.Equal(value, args.RootElement.GetProperty(property).GetString());
            }
            await outgoing.WriteAsync(new()
            {
                Generation = generation, Output = new() { OpId = execute.OpId, Seq = 1,
                    Kind = Wire.OutputKind.Stdout, Data = ByteString.CopyFromUtf8(result) }
            }, Ct);
            Assert.Equal(1ul, (await Next()).Ack.ThroughSeq);
            await outgoing.WriteAsync(new()
            {
                Generation = generation, Receipt = new() { OpId = execute.OpId, Status = Wire.Status.Completed,
                    PayloadHash = execute.PayloadHash, LastSeq = 1, ExitCode = 0 }
            }, Ct);
            Assert.True((await Next()).Ack.FinalReceipt);
        }

        var readCall = Call();
        var read = remote.Files.OpenReadAsync(readCall, "x", Ct);
        await Reply("read_file", "hello", "path", "x");
        Assert.Equal("hello", await new StreamReader(await read).ReadToEndAsync(Ct));
        Assert.Equal("hello", await new StreamReader(await remote.Files.OpenReadAsync(readCall, "x", Ct)).ReadToEndAsync(Ct));
        var edit = remote.Files.ApplyPatchAsync(Call(), "diff", Ct);
        await Reply("edit_file", "changed", "patch", "diff");
        await edit;
        var shell = await remote.Shell.RunAsync(Call(), "echo ok", ".", Ct);
        await Reply("run_command", "ok", "command", "echo ok");
        Assert.Equal(OperationState.Completed, (await shell.WaitAsync(Ct)).State);
        var git = await remote.Git.RunAsync(Call(), ["status"], Ct);
        await Reply("git", "", "action", "status");
        Assert.Equal(0, (await git.WaitAsync(Ct)).ExitCode);
        var dirty = control.RebindAsync("w", "agent", null, _ => Task.FromResult(true), Ct);
        await Reply("git", " M changed", "action", "status");
        await Assert.ThrowsAsync<NodeUnavailableException>(() => dirty);
        control.Revoke("w", id);
        try { Assert.False(await incoming.MoveNext(Ct)); }
        catch (RpcException ex) { Assert.False(Ct.IsCancellationRequested, ex.StatusCode.ToString()); }
        using var denied = client.Connect(metadata, cancellationToken: Ct);
        await denied.RequestStream.WriteAsync(new() { Hello = Hello() }, Ct);
        var error = await Assert.ThrowsAsync<RpcException>(() => denied.ResponseStream.MoveNext(Ct));
        Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
        await host.StopAsync(Ct);
    }

    public void Dispose()
    {
        _limit.Dispose();
        File.Delete(_db);
    }
}
