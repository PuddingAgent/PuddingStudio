using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control.Tests;

public sealed partial class ControlTests
{
    [Fact]
    public async Task CancelTargetsOnlyTheLiveOperationAndWaitsForTheReceipt()
    {
        using var control = Open();
        var token = Pair(control);
        var link = control.Connect(token, Hello());
        var other = control.Connect(Pair(control), Hello());
        control.BindNew("w", "a", link.Id);
        var call = Call();
        var stream = control.Resolve("w", "a", "t")!.StartCli(call, "send", new { privateArgument = "private" }, Ct);
        Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await link.ReadAsync(Ct)).Lease);
        var execute = (await link.ReadAsync(Ct)).Execute;
        Assert.Null(control.Operations("other", link.Id));
        Assert.Empty(control.Operations("w", other.Id)!.Active);
        Assert.Null(control.CancelOperation("other", link.Id, call.OperationId));
        Assert.Null(control.CancelOperation("w", other.Id, call.OperationId));
        Assert.Null(control.CancelOperation("w", link.Id, OperationId.New()));

        _clock.Now = _clock.Now.AddSeconds(2);
        var op = Assert.Single(control.Operations("w", link.Id)!.Active);
        Assert.Equal(new NodeOperationView(execute.OpId, "cli.session.send", "a", "t", true,
            _clock.Now.AddSeconds(-2), call.Deadline, 2000, "Running", null), op);
        control.Disconnect(link);
        Assert.Throws<NodeUnavailableException>(() => control.CancelOperation("w", link.Id, call.OperationId));
        var resumed = control.Connect(token, Hello());
        Assert.NotNull((await resumed.ReadAsync(Ct)).HelloAck);
        Assert.NotNull((await resumed.ReadAsync(Ct)).Lease);
        Assert.Equal(execute.OpId, (await resumed.ReadAsync(Ct)).Resume.OpId);
        Assert.Equal(op, control.CancelOperation("w", link.Id, call.OperationId));
        Assert.Equal(execute.OpId, (await resumed.ReadAsync(Ct)).Cancel.OpId);
        Assert.Single(control.Operations("w", link.Id)!.Active);
        Assert.True(control.Receive(resumed, new() { Generation = resumed.Generation, Receipt = new()
        {
            OpId = execute.OpId, Status = Wire.Status.Cancelled, PayloadHash = execute.PayloadHash,
            ErrorCode = "private diagnostic", Result = ByteString.CopyFromUtf8("private result")
        } }));
        Assert.Equal(OperationState.Cancelled, (await stream.WaitAsync(Ct)).State);
        Assert.Throws<NodeUnavailableException>(() => control.CancelOperation("w", link.Id, call.OperationId));
        _clock.Now = _clock.Now.AddSeconds(4);
        var snapshot = control.Operations("w", link.Id)!;
        Assert.Empty(snapshot.Active);
        Assert.Equal(op with { Status = "Cancelled" }, Assert.Single(snapshot.Recent));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public async Task RecentHistoryIsBoundedPerNodeAndNewestFirst()
    {
        using var control = Open();
        var link = control.Connect(Pair(control), Hello());
        var other = control.Connect(Pair(control), Hello());
        control.BindNew("w", "a", link.Id);
        var remote = control.Resolve("w", "a")!;
        Assert.NotNull((await link.ReadAsync(Ct)).HelloAck);
        for (int i = 0; i < 12; i++)
        {
            var op = remote.InvokeAsync(new(new("op" + i), _clock.Now.AddMinutes(1)), "read_file", new { }, Ct);
            Assert.NotNull((await link.ReadAsync(Ct)).Lease);
            var request = (await link.ReadAsync(Ct)).Execute;
            Assert.True(control.Receive(link, new() { Generation = link.Generation, Receipt = new()
                { OpId = request.OpId, PayloadHash = request.PayloadHash, Status = Wire.Status.Completed } }));
            Assert.True((await link.ReadAsync(Ct)).Ack.FinalReceipt);
            Assert.True((await op).Success);
        }
        Assert.Empty(control.Operations("w", other.Id)!.Recent);
        Assert.Equal(Enumerable.Range(2, 10).Reverse().Select(i => "op" + i),
            control.Operations("w", link.Id)!.Recent.Select(r => r.OpId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingCommandKeepsOriginalStartAcrossRestart(bool legacy)
    {
        var start = _clock.Now;
        NodeId id;
        using (var control = Open())
        {
            id = control.Connect(Pair(control), Hello()).Id;
            control.BindNew("w", "a", id);
            control.Resolve("w", "a")!.StartCli(Call(), "send", new { }, Ct);
        }
        if (legacy)
        {
            using var db = new SqliteConnection($"Data Source={_db};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE cli_op_starts";
            cmd.ExecuteNonQuery();
        }
        _clock.Now = start.AddSeconds(30);
        using var resumed = Open();
        var op = Assert.Single(resumed.Operations("w", id)!.Active);
        Assert.Equal(legacy ? null : start.ToUnixTimeMilliseconds(), op.StartedAt?.ToUnixTimeMilliseconds());
        Assert.Equal(legacy ? null : 30000L, op.ElapsedMs);
    }

    [Fact]
    public void AuditFiltersAreScopedAndCursorDoesNotRepeatRowsAfterConcurrentInsert()
    {
        var node = Guid.NewGuid();
        var from = DateTimeOffset.FromUnixTimeMilliseconds(_clock.Now.ToUnixTimeMilliseconds());
        _clock.Now = from.AddMilliseconds(-1);
        using var control = Open();
        void Write(string workspace = "w", string actor = "u", string action = "override",
            string task = "t", Guid? id = null, int status = 204) =>
            control.AuditManagement(actor, workspace, action, (id ?? node).ToString(), "a", task, status);
        Write();
        _clock.Now = from;
        Write(status: 400);
        Write("other");
        Write(actor: "other");
        Write(action: "drain");
        Write(task: "other");
        Write(id: Guid.NewGuid());
        Write();
        Write(status: 409);
        _clock.Now = from.AddMilliseconds(1);
        Write();
        var query = new NodeAuditQuery(node, "u", "t", "override", from, from, Limit: 2);
        var first = control.Audit("w", query);
        Assert.Equal([409, 204], first.Items.Select(r => r.Status));
        Assert.Equal(first.Items.Last().Id, first.NextCursor);
        _clock.Now = from;
        Write();
        var second = control.Audit("w", query with { Cursor = first.NextCursor });
        Assert.Equal(400, Assert.Single(second.Items).Status);
        Assert.Null(second.NextCursor);
        Assert.Empty(control.Audit("w", new(Actor: "u' OR 1=1 --")).Items);
        foreach (var invalid in new NodeAuditQuery[] { new(Limit: 0), new(Limit: 101), new(Cursor: 0),
                     new(From: from, To: from.AddMilliseconds(-1)), new(NodeId: Guid.Empty) })
            Assert.Throws<ArgumentException>(() => control.Audit("w", invalid));
    }

    [Fact]
    public async Task StateEventsCoverTimeoutRecoveryDrainAndStaleDisconnect()
    {
        using var control = Open();
        using var subscription = control.Subscribe("w");
        using var other = control.Subscribe("other");
        var token = Pair(control);
        var link = control.Connect(token, Hello());
        async Task Expect(string state)
        {
            var message = await subscription.Reader.ReadAsync(Ct);
            Assert.Equal("node.state_changed", message.Type);
            Assert.Equal(link.Id.ToString(), message.NodeId);
            Assert.Equal(state, message.State);
        }
        await Expect("Online");
        _clock.Now = _clock.Now.AddSeconds(46);
        await Expect("Suspect");
        Assert.True(control.Receive(link, new() { Generation = link.Generation, Heartbeat = new() }));
        await Expect("Online");
        control.Drain("w", link.Id, true);
        control.Drain("w", link.Id, true);
        await Expect("Draining");
        control.Drain("w", link.Id, false);
        await Expect("Online");
        _clock.Now = _clock.Now.AddSeconds(301);
        await Expect("Fenced");
        var resumed = control.Connect(token, Hello());
        await Expect("Online");
        control.Disconnect(link);
        Assert.False(subscription.Reader.TryRead(out _));
        control.Disconnect(resumed);
        await Expect("Offline");
        control.Revoke("w", link.Id);
        await Expect("Revoked");
        Assert.False(other.Reader.TryRead(out _));
        subscription.Dispose();
        Assert.True(subscription.Reader.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public void SlowSubscriberKeepsLatestChangesAndControlDisposalClosesReaders()
    {
        using var control = Open();
        var link = control.Connect(Pair(control), Hello());
        using var slow = control.Subscribe("w");
        using var live = control.Subscribe("w");
        for (int i = 0; i < 131; i++)
        {
            control.Drain("w", link.Id, i % 2 == 0);
            Assert.True(live.Reader.TryRead(out _));
        }
        var retained = new List<NodeHealthEvent>();
        while (slow.Reader.TryRead(out var message)) retained.Add(message);
        Assert.Equal(128, retained.Count);
        Assert.Equal("Draining", retained.Last().State);
        control.Dispose();
        Assert.True(live.Reader.Completion.IsCompletedSuccessfully);
        Assert.True(slow.Reader.Completion.IsCompletedSuccessfully);
        Assert.Throws<ObjectDisposedException>(() => control.Subscribe("w"));
    }

    [Fact]
    public void DiskEventsUseValidatedMetricsAndMonotonicCooldownAcrossReconnect()
    {
        using var control = Open();
        using var one = control.Subscribe("w");
        using var two = control.Subscribe("w");
        using var other = control.Subscribe("other");
        var token = Pair(control);
        var link = control.Connect(token, Hello());
        Assert.True(one.Reader.TryRead(out _));
        Assert.True(two.Reader.TryRead(out _));
        void Beat(Wire.NodeMetrics metrics) => Assert.True(control.Receive(link, new()
            { Generation = link.Generation, Heartbeat = new() { Metrics = metrics } }));
        Beat(new());
        Beat(new() { DiskFreeBytes = -1, RootDiskFreeBytes = 2, RootDiskTotalBytes = 1 });
        Beat(new() { DiskFreeBytes = 1L << 30 });
        Assert.False(one.Reader.TryRead(out _));
        Beat(new() { DiskFreeBytes = 0 });
        Assert.True(one.Reader.TryRead(out var alert));
        Assert.Equal(new NodeHealthEvent("node.disk_low", link.Id.ToString(), "Online", _clock.Now, true), alert);
        Assert.True(two.Reader.TryRead(out var copy));
        Assert.Equal(alert, copy);
        link = control.Connect(token, Hello());
        _clock.Milliseconds = 299999;
        Beat(new() { DiskFreeBytes = 0 });
        Assert.False(one.Reader.TryRead(out _));
        _clock.Milliseconds++;
        Beat(new() { RootDiskFreeBytes = (1L << 30) - 1 });
        Assert.True(one.Reader.TryRead(out var root));
        Assert.True(root.RootDiskLow);
        Assert.False(root.DataDiskLow);
        Assert.False(other.Reader.TryRead(out _));
    }
}
