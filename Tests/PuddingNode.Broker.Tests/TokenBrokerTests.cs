using System.Diagnostics;
using Google.Protobuf;
using Pudding.TestCommon;
using PuddingExecution.Contracts;
using PuddingNode.CA;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Broker.Tests;

[Trait("Component", "PuddingNode.Broker")]
public sealed class TokenBrokerTests
{
    private readonly TestTimeProvider _clock = new();
    private readonly NodePolicy _policy = new("home", ["ws"], [], [], IsolationTier.Vm, EgressEnforcement.Strict);
    private static Wire.Hello Hello => new() { Version = 1 };

    [Fact]
    public async Task V1AndExplicitToolsGateOnlyNewExecutions()
    {
        var authority = new PuddingNodeCA(new(), _clock);
        var node = authority.Enroll(authority.Invite(_policy).Token, [], "device");
        var header = "Bearer " + Convert.ToBase64String(node.NodeToken);
        using var broker = new NodeBroker(authority, _ => _policy, _clock);
        var link = broker.Connect(header, Wire.Hello.Parser.ParseFrom(new byte[] { 8, 1 }));
        Assert.Equal(9, link.SupportedTools.Count);
        Assert.Equal(0u, link.ToolProtocolVersion);
        Assert.True(link.Supports(new() { Tool = "cli.session.send" }));
        var op = OperationId.New();
        var call = new Wire.ToolCall
        {
            Lease = new() { WorkspaceId = "ws", SlotId = "slot", LeaseId = "lease" }, Tool = "file.grep"
        };
        var denied = broker.Dispatch(link, op, call);
        Assert.Equal(DispatchKind.Unsupported, denied.Kind);
        Assert.Equal("node.tool_unsupported", denied.Receipt!.ErrorCode);
        call.Tool = "read_file";
        Assert.Equal(DispatchKind.Started, broker.Dispatch(link, op, call).Kind);
        Assert.NotNull((await link.ReadAsync()).HelloAck);
        Assert.Equal(call, Wire.ToolCall.Parser.ParseFrom((await link.ReadAsync()).Execute.Payload));

        var hello = new Wire.Hello { Version = 1, ToolProtocolVersion = 1, SupportsProbes = true,
            SupportedTools = { "git.status", "made.up", "file.grep" }, ProbeKeys = { "shell.sh", "other" } };
        link = broker.Connect(header, hello);
        Assert.Equal(["file.grep", "git.status"], link.SupportedTools.Order());
        Assert.Equal("shell.sh", Assert.Single(link.ProbeKeys));
        Assert.Equal(DispatchKind.Attached, broker.Dispatch(link, op, call).Kind);
        Assert.Equal(DispatchKind.Unsupported, broker.Dispatch(link, OperationId.New(), call).Kind);
        Assert.True(link.Supports(new() { Tool = "git", Arguments = ByteString.CopyFromUtf8("""{"action":"status"}""") }));
        Assert.False(link.Supports(new() { Tool = "git", Arguments = ByteString.CopyFromUtf8("""{"action":"push"}""") }));
        Assert.False(broker.RefreshCapabilities(link, new() { SupportedTools = { "bad name" } }));
        Assert.Contains("file.grep", link.SupportedTools.AsEnumerable());
        Assert.True(broker.RefreshCapabilities(link, new()));
        Assert.Empty(link.SupportedTools);
        Assert.False(link.Supports(call));
        hello.SupportedTools.Add(Enumerable.Repeat("file.read", 129));
        Assert.Throws<InvalidDataException>(() => broker.Connect(header, hello));
        Assert.False(link.Closed.IsCancellationRequested);
    }

    [Fact]
    public async Task PlainJoinAndBearerReconnectKeepGenerationAndOperationRules()
    {
        var authority = new PuddingNodeCA(new(), _clock);
        var join = new Wire.JoinRequest
        {
            Token = ByteString.CopyFrom(authority.Invite(_policy).Token), HardwareFingerprint = "device"
        };
        var node = authority.Enroll(join.Token.Span, join.CsrDer.Span, join.HardwareFingerprint);
        var reply = new Wire.CertificateReply { NodeToken = ByteString.CopyFrom(node.NodeToken) };
        var received = Wire.CertificateReply.Parser.ParseFrom(reply.ToByteArray());
        Assert.Empty(received.CertificateDer);
        var header = "Bearer " + received.NodeToken.ToBase64();
        using var broker = new NodeBroker(authority, id => id == node.Id ? node.Policy : null, _clock);
        var first = broker.Connect(header, Hello);
        Assert.Equal(node.Id, first.Id);
        Assert.NotNull((await first.ReadAsync()).HelloAck);
        var operation = OperationId.New();
        var call = new Wire.ToolCall
        {
            Lease = new() { WorkspaceId = "ws", SlotId = "slot", LeaseId = "lease" }, Tool = "read_file"
        };
        Assert.Equal(DispatchKind.Started, broker.Dispatch(first, operation, call).Kind);
        var next = broker.Connect(header, Hello);
        Assert.True(next.Generation > first.Generation);
        Assert.True(first.Closed.IsCancellationRequested);
        Assert.Equal(DispatchKind.Attached, broker.Dispatch(next, operation, call).Kind);
        call.Tool = "write_file";
        Assert.Equal(DispatchKind.InvalidRequest, broker.Dispatch(next, operation, call).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationCutsStreamWithinOneSecondAndRejectsReconnect(bool byDigest)
    {
        var authority = new PuddingNodeCA(new(), _clock);
        var node = authority.Enroll(authority.Invite(_policy).Token, [], "device");
        var identity = authority.AuthenticateToken(node.NodeToken);
        var header = "Bearer " + Convert.ToBase64String(node.NodeToken);
        using var broker = new NodeBroker(authority, _ => _policy, _clock);
        var link = broker.Connect(header, Hello);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = link.Closed.Register(() => stopped.TrySetResult());
        var started = Stopwatch.GetTimestamp();
        if (byDigest) authority.Revocations.RevokeToken(identity.TokenDigest);
        else authority.Revocations.Revoke(node.Id);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
        Assert.Equal(NodeState.Revoked, broker.StateOf(node.Id));
        Assert.Throws<UnauthorizedAccessException>(() => broker.Connect(header, Hello));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => link.ReadAsync().AsTask());
    }

    [Fact]
    public void TlsUsesBearerAndRefusesPlainTransportOrIncorrectAuthorization()
    {
        var authority = new PuddingNodeCA(new(), _clock, TransportMode.Tls);
        var invite = authority.Invite(_policy);
        var node = authority.Enroll(invite.Token, [], "device");
        var header = "Bearer " + Convert.ToBase64String(node.NodeToken);
        using var broker = new NodeBroker(authority, _ => _policy, _clock);
        Assert.Throws<UnauthorizedAccessException>(() => broker.Connect(header, Hello));
        foreach (var bad in new[] { "", "Basic " + header[7..], "Bearer " + new string('!', 44),
                     "Bearer " + Convert.ToBase64String(invite.Token) })
            Assert.Throws<UnauthorizedAccessException>(() => broker.Connect(bad, Hello, TransportMode.Tls));
        Assert.Equal(node.Id, broker.Connect(header, Hello, TransportMode.Tls).Id);
    }
}
