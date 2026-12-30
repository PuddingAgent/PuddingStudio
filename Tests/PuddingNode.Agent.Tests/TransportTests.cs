using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingNode.Broker;
using PuddingNode.Control;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingNode.CA;
using PuddingNode.Protocol.V1;
using Contracts = PuddingExecution.Contracts;

namespace PuddingNode.Agent.Tests;

[Trait("Component", "PuddingNode.Agent")]
public sealed class TransportTests
{
    [Fact]
    public async Task DeniedLoopbackStreamStopsRunningCommandBeforeEngineDisposal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory("node-denial-").FullName;
        try
        {
            using var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            port.Start();
            using var endpoint = new NodeEndpoint("127.0.0.1", ((IPEndPoint)port.LocalEndpoint).Port, "plain", true);
            port.Stop();
            using var core = new NodeControl(Path.Combine(dir, "fixture.sqlite"), TimeProvider.System,
                NullLogger<NodeControl>.Instance, endpoint);
            await using var listener = new NodeListener(core);
            await listener.StartAsync(ct);
            var config = new NodeConfig { Endpoint = new(endpoint.Url), TransportMode = endpoint.Mode };
            using (var join = new ControlClient(config))
                await join.EnrollAsync(core.Invite("w").Token, "fixture", ct);
            await using var guard = new NodeEgressGuard();
            await using var engine = new NodeEngine(dir, new(dir, guard));
            using var client = new ControlClient(config);
            var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = client.RunAsync(engine, [], message =>
            {
                if (message == "Connected") online.TrySetResult();
            }, ct);
            await online.Task.WaitAsync(ct);
            var id = new Contracts.NodeId(Guid.Parse(Assert.Single(core.List("w")).NodeId));
            core.BindNew("w", "agent", id);
            var remote = core.Resolve("w", "agent")!;
            var cmd = OperatingSystem.IsWindows() ? "echo ready & ping -n 60 127.0.0.1 > nul" : "echo ready; sleep 60";
            var stream = await remote.Shell.RunAsync(new(Contracts.OperationId.New(), DateTimeOffset.UtcNow.AddMinutes(1)),
                cmd, ".", ct);
            await using var chunks = stream.ReadAsync(0, ct).GetAsyncEnumerator();
            Assert.True(await chunks.MoveNextAsync());
            Assert.Equal(1u, engine.Heartbeat().Heartbeat.ActiveRuns);
            core.Revoke("w", id);
            var error = await Assert.ThrowsAsync<RpcException>(() => run.WaitAsync(TimeSpan.FromSeconds(4), ct));
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
            Assert.Empty(engine.Heartbeat().Heartbeat.ActiveLeases);
            Assert.Equal(0u, engine.Heartbeat().Heartbeat.ActiveRuns);
            await listener.StopAsync(ct);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TlsIsDefaultAndNeverDowngrades()
    {
        var config = new NodeConfig { Endpoint = new("https://localhost:7001") };
        config.Validate();
        Assert.Equal(Contracts.TransportMode.Tls, config.TransportMode);
        var bad = new NodeConfig { Endpoint = new("http://localhost:7001") };
        Assert.Throws<ArgumentException>(bad.Validate);
        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 32, 60, 60 },
            Enumerable.Range(0, 8).Select(i => ControlClient.Backoff(i, 0.5).TotalSeconds));
    }

    [Theory]
    [InlineData(Contracts.TransportMode.Plain)]
    [InlineData(Contracts.TransportMode.Tls)]
    [InlineData(Contracts.TransportMode.Mtls)]
    public async Task JoinConnectHeartbeatDropThenResumeAgainstBroker(Contracts.TransportMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var root = PuddingNodeCA.CreateRoot(signing, DateTimeOffset.UtcNow);
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA384);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var leaf = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
        using var ephemeral = leaf.CopyWithPrivateKey(serverKey);
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        var authority = new PuddingNodeCA(new(), TimeProvider.System, mode,
            mode == Contracts.TransportMode.Mtls ? root : null);
        var policy = new Contracts.NodePolicy("test", ["default"], [], [],
            Contracts.IsolationTier.SharedHost, Contracts.EgressEnforcement.Advisory);
        using var broker = new NodeBroker(authority, _ => policy, TimeProvider.System, new(HeartbeatSeconds: 1));
        var service = new TestService(authority, broker);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            if (mode != Contracts.TransportMode.Plain)
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = cert;
                    if (mode != Contracts.TransportMode.Mtls) return;
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    https.ClientCertificateValidation = (peer, _, _) => authority.Authenticate(peer) != null;
                });
        }));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        app.MapGrpcService<TestService>();
        await app.StartAsync(ct);
        var dir = Directory.CreateTempSubdirectory("agent-transport-").FullName;
        try
        {
            var config = new NodeConfig
            {
                Endpoint = new(app.Urls.Single()), TransportMode = mode,
                RootCertificate = mode == Contracts.TransportMode.Plain ? null : root.RawData
            };
            var invite = authority.Invite(policy);
            using var home = new NodeHome(dir);
            using (var join = new ControlClient(config)) await join.EnrollAsync(invite.Token, home.ServiceName, ct);
            home.Save(config);
            Assert.DoesNotContain(Convert.ToBase64String(invite.Token), File.ReadAllText(Path.Combine(dir, "node.json")));
            Assert.Equal(mode == Contracts.TransportMode.Mtls, config.Certificate != null);
            await using var guard = new NodeEgressGuard();
            var executor = new NodeExecutor(dir, guard);
            await using var engine = new NodeEngine(dir, executor);
            using var client = new ControlClient(home.Load());
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var run = client.RunAsync(engine, [new() { Key = "os", Value = "test" }], home.Log, stop.Token);
            try
            {
                await await Task.WhenAny(service.Done.Task.WaitAsync(ct), run);
                Assert.True(service.Done.Task.IsCompletedSuccessfully);
                Assert.Equal(2, service.Connections);
                Assert.Equal(1, service.Outputs);
                Assert.True(service.SawHeartbeat);
                Assert.Single(File.ReadAllLines(new Workspace(dir, Calls.Lease).Resolve("count.txt")));
            }
            finally
            {
                await stop.CancelAsync();
                try { await run; }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(dir, true);
        }
    }

    // Real loopback HTTP/2 adapter. Drop the first connection after the broker commits seq 1,
    // before the node receives its ACK. A duplicate dispatch must attach without another process.
    private sealed class TestService(PuddingNodeCA authority, NodeBroker broker) : NodeChannel.NodeChannelBase
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Connections, Outputs;
        public bool SawHeartbeat;
        private readonly Contracts.OperationId _id = Contracts.OperationId.New();

        public override Task<CertificateReply> Join(JoinRequest request, ServerCallContext context)
        {
            var enrolled = authority.Enroll(request.Token.Span, request.CsrDer.Span, request.HardwareFingerprint);
            using var cert = enrolled.Certificate;
            return Task.FromResult(new CertificateReply
            {
                CertificateDer = ByteString.CopyFrom(cert?.RawData ?? []),
                NodeToken = ByteString.CopyFrom(enrolled.NodeToken)
            });
        }

        public override async Task Connect(IAsyncStreamReader<NodeFrame> input,
            IServerStreamWriter<ControlFrame> output, ServerCallContext context)
        {
            var ct = context.CancellationToken;
            try
            {
                Assert.True(await input.MoveNext(ct));
                var hello = input.Current.Hello;
                Assert.Equal("os", Assert.Single(hello.Facts).Key);
                var link = authority.Mode == Contracts.TransportMode.Mtls
                    ? broker.Connect(context.GetHttpContext().Connection.ClientCertificate!, hello)
                    : broker.Connect(context.RequestHeaders.Single(h => h.Key == "authorization").Value, hello, authority.Mode);
                var attempt = Interlocked.Increment(ref Connections);
                await output.WriteAsync(await link.ReadAsync(ct));
                Assert.True(hello.SupportsProbes);
                var ping = await link.ReadAsync(ct);
                Assert.NotNull(ping.Ping);
                await output.WriteAsync(ping);
                Assert.True(broker.UpdateLease(link, Calls.Grant().Lease));
                await output.WriteAsync(await link.ReadAsync(ct));
                var command = OperatingSystem.IsWindows() ? "echo one>>count.txt & echo hello" : "echo one >>count.txt; echo hello";
                var call = Calls.Call("run_command", new { command });
                var dispatch = broker.Dispatch(link, _id, call);
                Assert.Equal(attempt == 1 ? DispatchKind.Started : DispatchKind.Attached, dispatch.Kind);
                await output.WriteAsync(await link.ReadAsync(ct));
                bool receipt = false;
                while (await input.MoveNext(ct))
                {
                    var frame = input.Current;
                    Assert.True(broker.Receive(link, frame));
                    if (frame.Output != null)
                    {
                        Outputs++;
                        Assert.True(broker.AcknowledgeOutput(link, _id, frame.Output.Seq));
                        broker.Disconnect(link);
                        return;
                    }
                    if (frame.Receipt != null)
                    {
                        Assert.Equal(Protocol.V1.Status.Completed, frame.Receipt.Status);
                        await output.WriteAsync(await link.ReadAsync(ct));
                        receipt = true;
                    }
                    if (frame.Heartbeat != null)
                    {
                        Assert.Equal(Calls.Lease, Assert.Single(frame.Heartbeat.ActiveLeases));
                        Assert.NotNull(link.RttMs);
                        Assert.True(frame.Heartbeat.Metrics.HasDiskTotalBytes);
                        SawHeartbeat = true;
                    }
                    if (receipt && SawHeartbeat) Done.TrySetResult();
                }
            }
            catch (Exception ex) { Done.TrySetException(ex); throw; }
        }
    }
}
