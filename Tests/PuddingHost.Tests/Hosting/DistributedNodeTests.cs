using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingAgent.Controllers;
using PuddingAgent.Services;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingNode.Control;
using PuddingCliRuntime;
using PuddingHost.Services;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingHost.Tests.Hosting;

public sealed class DistributedNodeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void DisabledDoesNotCreateStateOrChangeToolResolution(string? flag)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationManager();
        config["Execution:DistributedNodes:Enabled"] = flag;
        config["Execution:DistributedNodes:Port"] = "8199";
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        services.AddDistributedNodes(config, PuddingDataPaths.FromRoot(dir));
        Assert.Empty(services);
        var launch = StudioRuntimeBridgeFactory.RouteCli(null, new("test", "a", "u", "codex", "local.exe"),
            "a", null, "journal", TimeSpan.FromMinutes(1), "auto");
        Assert.Null(launch.Remote);
        Assert.Equal("local.exe", launch.Executable);
        Assert.IsType<HostedCliProcess>(launch.Executor());
        Assert.False(Directory.Exists(dir));
    }

    private sealed class NodeManagementTestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory log, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Test-Role", out var role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var user = new ClaimsIdentity([new Claim(ClaimTypes.Role, role.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(user), Scheme.Name)));
        }
    }

    private static WebApplication CreateNodeHost(DirectoryInfo root, int port, bool enabled)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Execution:DistributedNodes:Enabled"] = enabled.ToString();
        builder.Configuration["Execution:DistributedNodes:ListenAddress"] = "127.0.0.1";
        builder.Configuration["Execution:DistributedNodes:Port"] = port.ToString();
        builder.Services.AddDistributedNodes(builder.Configuration, PuddingDataPaths.FromRoot(root.FullName));
        builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, NodeManagementTestAuthentication>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(DistributedNodesController).Assembly);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        return app;
    }

    [Fact]
    public async Task RestartWithNodesDisabledReleasesPortUsesLocalCliAndPreservesRegistration()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("pudding-rollback-");
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            const string route = "/api/workspaces/test/nodes";
            string? registered = null;
            foreach (bool enabled in new[] { true, false, true })
            {
                await using var app = CreateNodeHost(root, port, enabled);
                await app.StartAsync(ct);
                using var http = app.GetTestClient();
                http.DefaultRequestHeaders.Add("Test-Role", "admin");
                if (registered == null)
                {
                    var control = app.Services.GetRequiredService<NodeControl>();
                    using var channel = GrpcChannel.ForAddress(app.Services.GetRequiredService<NodeEndpoint>().Url);
                    await new Wire.NodeChannel.NodeChannelClient(channel).JoinAsync(new Wire.JoinRequest
                    {
                        HardwareFingerprint = "rollback", Token = ByteString.CopyFrom(control.Invite("test").Token)
                    }, cancellationToken: ct);
                    registered = Assert.Single(control.List("test")).NodeId;
                }
                var listing = await http.GetFromJsonAsync<JsonElement>(route, ct);
                Assert.Equal(enabled, listing.GetProperty("enabled").GetBoolean());
                var nodes = listing.GetProperty("nodes").EnumerateArray();
                if (enabled)
                    Assert.Equal(registered, Assert.Single(nodes).GetProperty("nodeId").GetString());
                else
                {
                    Assert.Empty(nodes);
                    Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync(route + "/pair", null, ct)).StatusCode);
                    Assert.Null(app.Services.GetService<IRemoteToolRouter>());
                    var launch = StudioRuntimeBridgeFactory.RouteCli(app.Services.GetService<NodeControl>(),
                        new("test", "a", "u", "codex", "local.exe"), "a", null, "journal", TimeSpan.FromMinutes(1), "auto");
                    Assert.Null(launch.Remote);
                    Assert.IsType<HostedCliProcess>(launch.Executor());
                    using var released = new TcpListener(IPAddress.Loopback, port);
                    released.Start();
                }
                await app.StopAsync(ct);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ManagementRbacAndApprovedRuntimeCallsReachOnlyThePairedNode()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("pudding-node-");
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            await using var app = CreateNodeHost(root, port, enabled: true);
            await app.StartAsync(ct);
            using var http = app.GetTestClient();
            const string route = "/api/workspaces/test/nodes";
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(route, ct)).StatusCode);
            http.DefaultRequestHeaders.Add("Test-Role", "user");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(route, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(route + "/pair", null, ct)).StatusCode);
            http.DefaultRequestHeaders.Remove("Test-Role");
            http.DefaultRequestHeaders.Add("Test-Role", "admin");
            var response = await http.PostAsync(route + "/pair", null, ct);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            var pair = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var command = pair.GetProperty("joinCommand").GetString()!;
            Assert.Contains($"--endpoint http://127.0.0.1:{port} --token-stdin", command);
            using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}");
            var client = new Wire.NodeChannel.NodeChannelClient(channel);
            var reply = await client.JoinAsync(new Wire.JoinRequest
            {
                HardwareFingerprint = "fake", Token = ByteString.FromBase64(command.Split('\'')[1])
            }, cancellationToken: ct);
            using var stream = client.Connect(new Metadata
                { { "authorization", "Bearer " + reply.NodeToken.ToBase64() } }, cancellationToken: ct);
            async Task<Wire.ControlFrame> Next()
            {
                Assert.True(await stream.ResponseStream.MoveNext(ct));
                return stream.ResponseStream.Current;
            }
            await stream.RequestStream.WriteAsync(new() { Hello = new() { Version = 1 } }, ct);
            var generation = (await Next()).Generation;
            var listing = await http.GetFromJsonAsync<JsonElement>(route, ct);
            Assert.DoesNotContain("digest", listing.ToString(), StringComparison.OrdinalIgnoreCase);
            var id = listing.GetProperty("nodes")[0].GetProperty("nodeId").GetString()!;
            var node = route + "/" + id;
            (await http.PutAsJsonAsync(node + "/name", new { name = "Ubuntu" }, ct)).EnsureSuccessStatusCode();
            var bindings = app.Services.GetRequiredService<INodeBindings>();
            Assert.Throws<ArgumentException>(() => bindings.BindNew("test", "a", null, true));
            Assert.Throws<UnauthorizedAccessException>(() => bindings.BindNew("test", "a", id, false));
            bindings.BindNew("test", "a", id, true);
            Assert.Equal("local", bindings.AgentNode("test", "existing"));

            CliLaunch Route(string agent) => StudioRuntimeBridgeFactory.RouteCli(
                app.Services.GetRequiredService<NodeControl>(), new("test", agent, "u", "codex", "local.exe"),
                agent, null, "journal", TimeSpan.FromMinutes(1), "auto");
            Assert.IsType<HostedCliProcess>(Route("existing").Executor());
            var bound = Route("a");
            Assert.Equal(id, bound.Remote!.Lease.PrimaryNodeId.ToString());
            Assert.Null(bound.Executable);
            Assert.IsNotType<HostedCliProcess>(bound.Executor());

            var router = app.Services.GetRequiredService<IRemoteToolRouter>();
            var firewall = new Mock<IAgentFirewall>();
            var registry = new Mock<IPuddingToolRegistry>();
            var local = new Mock<IPuddingTool>(MockBehavior.Strict);
            var service = new PuddingToolExecutionService(registry.Object,
                new SandboxExecutor(NullLogger<SandboxExecutor>.Instance), NullLogger<PuddingToolExecutionService>.Instance,
                firewall: firewall.Object, remoteTools: router);
            Task<ToolExecutionResult> Invoke(string tool, string json, bool allow = true)
            {
                local.SetupGet(x => x.Descriptor).Returns(new ToolDescriptor
                {
                    ToolId = tool, Name = tool, Description = tool, Category = ToolCategory.FileSystem
                });
                registry.Setup(r => r.GetTool(tool, It.IsAny<ToolExecutionContext>())).Returns(local.Object);
                firewall.Setup(f => f.EvaluateAsync(It.IsAny<FirewallContext>(), ct))
                    .ReturnsAsync(allow ? FirewallDecision.Allow() : FirewallDecision.Deny("denied", FirewallGate.Authorization));
                return service.ExecuteAsync(tool, json, new ToolExecutionContext
                {
                    WorkspaceId = "test", AgentInstanceId = "a", SessionId = "s", ToolCallId = Guid.NewGuid().ToString("N")
                }, null, ct);
            }
            async Task<JsonElement> Answer(string name, string output)
            {
                Assert.NotNull((await Next()).Lease);
                var commandFrame = (await Next()).Execute;
                var call = Wire.ToolCall.Parser.ParseFrom(commandFrame.Payload);
                Assert.Equal(name, call.Tool);
                await stream.RequestStream.WriteAsync(new()
                {
                    Generation = generation, Receipt = new() { OpId = commandFrame.OpId, Status = Wire.Status.Completed,
                        ExitCode = 0, Result = ByteString.CopyFromUtf8(output), PayloadHash = commandFrame.PayloadHash }
                }, ct);
                Assert.True((await Next()).Ack.FinalReceipt);
                return JsonSerializer.Deserialize<JsonElement>(call.Arguments.Span);
            }
            Assert.False((await Invoke("shell", """{"command":"denied"}""", false)).Success);
            var read = Invoke("file_read", """{"path":"x"}""");
            await Answer("read_file", "abc");
            Assert.Equal("abc", (await read).Output);
            var edit = Invoke("file_patch", """{"path":"x","operations":[{"old_text":"b","new_text":"B"}]}""");
            await Answer("read_file", "abc");
            Assert.Equal("aBc", (await Answer("write_file", "")).GetProperty("data").GetString());
            Assert.True((await edit).Success);
            var diff = Invoke("apply_patch", JsonSerializer.Serialize(new
            {
                patch_text = "--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n"
            }));
            Assert.Equal("x", (await Answer("read_file", "old\n")).GetProperty("path").GetString());
            Assert.Equal("new\n", (await Answer("write_file", "")).GetProperty("data").GetString());
            Assert.True((await diff).Success);
            var shell = Invoke("shell", """{"command":"echo ok","working_directory":"src"}""");
            Assert.Equal("src", (await Answer("run_command", "ok")).GetProperty("cwd").GetString());
            Assert.Equal("ok", (await shell).Output);
            var git = Invoke("git_status", "{}");
            Assert.Equal("status", (await Answer("git", "")).GetProperty("action").GetString());
            Assert.True((await git).Success);
            (await http.PutAsJsonAsync(node + "/drain", new { draining = true }, ct)).EnsureSuccessStatusCode();
            Assert.Throws<NodeUnavailableException>(() => Route("a"));
            Assert.False((await Invoke("shell", """{"command":"blocked"}""")).Success);
            (await http.PostAsync(node + "/revoke", null, ct)).EnsureSuccessStatusCode();
            Assert.False((await Invoke("file_read", """{"path":"x"}""")).Success);
            local.Verify(x => x.ExecuteAsync(It.IsAny<ToolExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            await app.StopAsync(ct);
        }
        finally { root.Delete(true); }
    }
}
