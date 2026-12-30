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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingTools.Routing;
using PuddingCliRuntime;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingHost.Tests.Hosting;

public sealed class DistributedNodeTests
{
    [Theory]
    [InlineData(null, false, null)]
    [InlineData("plain", false, "192.168.1.0/24")]
    [InlineData("plain", true, null)]
    [InlineData("unknown", true, "192.168.1.0/24")]
    public void IncompleteConfigurationNeverFallsBackToPlain(string? transport, bool allowPlain, string? network)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationManager();
        const string prefix = "Execution:DistributedNodes:";
        config[prefix + "Enabled"] = "true";
        config[prefix + "ListenAddress"] = "192.168.1.2";
        config[prefix + "Transport"] = transport;
        config[prefix + "AllowPlain"] = allowPlain.ToString();
        config[prefix + "TrustedNetwork"] = network;
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        services.AddDistributedNodes(config, PuddingDataPaths.FromRoot(dir));
        using var provider = services.BuildServiceProvider();
        Assert.ThrowsAny<ArgumentException>(() => provider.GetRequiredService<NodeEndpoint>());
        Assert.False(Directory.Exists(dir));
    }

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
            if (role != "unidentified")
                user.AddClaim(new Claim(ClaimTypes.NameIdentifier, role == "admin" ? "operator" : "member"));
            if (role == "ambiguous") user.AddClaim(new Claim("sub", "operator"));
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
        builder.Configuration["Execution:DistributedNodes:Transport"] = "plain";
        builder.Configuration["Execution:DistributedNodes:AllowPlain"] = "true";
        var paths = PuddingDataPaths.FromRoot(root.FullName);
        builder.Services.AddDistributedNodes(builder.Configuration, paths);
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root.FullName, "platform.db"), Pooling = false };
        builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(connection.ToString()));
        builder.Services.AddSingleton(sp => new WorkspaceAgentFileService(paths, null!, null!,
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance));
        var project = Path.Combine(root.FullName, "project");
        LibGit2Sharp.Repository.Init(project);
        builder.Services.AddSingleton(Mock.Of<IWorkspaceProjectRootResolver>(r => r.ResolveProjectRoot("test") == project));
        builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, NodeManagementTestAuthentication>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(DistributedNodesController).Assembly);
        var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        if (db.Database.EnsureCreated())
        {
            var team = new TeamEntity { TeamId = "team", Name = "Team" };
            var member = new AppUserEntity { UserId = "member", Email = "member@example.test" };
            db.AppUsers.Add(new() { UserId = "operator", Email = "admin@example.test", UserType = UserType.Admin });
            db.Workspaces.AddRange(
                new WorkspaceEntity { WorkspaceId = "test", Slug = "test", Team = team,
                    Members = { new() { User = member, AccessLevel = WorkspaceAccessPolicy.ReadOnly } } },
                new WorkspaceEntity { WorkspaceId = "other", Slug = "other", Team = team,
                    CompanySharingEnabled = true, CompanyAccessPolicy = WorkspaceAccessPolicy.ReadOnly },
                new WorkspaceEntity { WorkspaceId = "disabled", Slug = "disabled", Team = team, IsEnabled = false,
                    Members = { new() { User = member } } },
                new WorkspaceEntity { WorkspaceId = "denied", Slug = "denied", Team = team,
                    Members = { new() { User = member, AccessLevel = WorkspaceAccessPolicy.None } } });
            db.WorkspaceTasks.Add(new() { WorkspaceId = "test", TaskId = "t", PreferredAgentId = "a" });
            db.SaveChanges();
        }
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        return app;
    }

    [Fact]
    public async Task InventoryRequiresExplicitMembershipEvenWhenNodesAreDisabled()
    {
        var root = Directory.CreateTempSubdirectory("node-membership-");
        try
        {
            await using var app = CreateNodeHost(root, 8211, enabled: false);
            await app.StartAsync();
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("Test-Role", "user");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/workspaces/test/nodes")).StatusCode);
            foreach (var workspace in new[] { "other", "denied", "missing", "disabled" })
                Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/api/workspaces/{workspace}/nodes")).StatusCode);
            foreach (var role in new[] { "unidentified", "ambiguous" })
            {
                using var invalid = app.GetTestClient();
                invalid.DefaultRequestHeaders.Add("Test-Role", role);
                Assert.Equal(HttpStatusCode.Forbidden, (await invalid.GetAsync("/api/workspaces/test/nodes")).StatusCode);
            }

            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            await db.AppUsers.Where(u => u.UserId == "member").ExecuteUpdateAsync(s => s.SetProperty(u => u.IsEnabled, false));
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/workspaces/test/nodes")).StatusCode);
            http.DefaultRequestHeaders.Remove("Test-Role");
            http.DefaultRequestHeaders.Add("Test-Role", "admin");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/workspaces/other/nodes")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/workspaces/missing/nodes")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/workspaces/disabled/nodes")).StatusCode);
        }
        finally { root.Delete(true); }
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
    public async Task ShellRouterReplaysCompletedCallAfterNodeControlRestartWithoutANewDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory("pudding-shell-replay-");
        var tool = new ToolDescriptor { ToolId = "shell", Name = "shell", Description = "shell" };
        var request = new ToolExecutionRequest
        {
            ToolCallId = "stable-call", ArgumentsJson = """{"command":"echo once"}""",
            Context = new() { WorkspaceId = "test", AgentInstanceId = "a", SessionId = "session" }
        };
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            ByteString? token = null;
            foreach (var first in new[] { true, false })
            {
                await using var app = CreateNodeHost(root, port, enabled: true);
                await app.StartAsync(ct);
                var control = app.Services.GetRequiredService<NodeControl>();
                var router = app.Services.GetRequiredService<IRemoteToolRouter>();
                using var channel = GrpcChannel.ForAddress(app.Services.GetRequiredService<NodeEndpoint>().Url);
                var client = new Wire.NodeChannel.NodeChannelClient(channel);
                token ??= (await client.JoinAsync(new Wire.JoinRequest
                {
                    Token = ByteString.CopyFrom(control.Invite("test").Token), HardwareFingerprint = "replay"
                }, cancellationToken: ct)).NodeToken;
                using var stream = client.Connect(new Metadata { { "authorization", "Bearer " + token.ToBase64() } },
                    cancellationToken: ct);
                async Task<Wire.ControlFrame> Next()
                {
                    Assert.True(await stream.ResponseStream.MoveNext(ct));
                    return stream.ResponseStream.Current;
                }
                await stream.RequestStream.WriteAsync(new() { Hello = new() { Version = 1 } }, ct);
                var generation = (await Next()).Generation;
                if (first) control.BindNew("test", "a", new(Guid.Parse(Assert.Single(control.List("test")).NodeId)));
                // No ExecutionDeadlineUtc: the router must recover the original deadline for the same ToolCallId.
                var pending = router.TryExecuteAsync(tool, request, ct);
                if (first)
                {
                    Assert.NotNull((await Next()).Lease);
                    var execute = (await Next()).Execute;
                    Assert.Equal("run_command", Wire.ToolCall.Parser.ParseFrom(execute.Payload).Tool);
                    await stream.RequestStream.WriteAsync(new() { Generation = generation, Receipt = new()
                    {
                        OpId = execute.OpId, PayloadHash = execute.PayloadHash, Status = Wire.Status.Completed,
                        ExitCode = 0, Result = ByteString.CopyFromUtf8("once")
                    } }, ct);
                    Assert.True((await Next()).Ack.FinalReceipt);
                }
                Assert.True(await pending is { Success: true, Output: "once", ExitCode: 0 });
                await stream.RequestStream.CompleteAsync();
                Assert.False(await stream.ResponseStream.MoveNext(ct));
                await app.StopAsync(ct);
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task CreateAgentAsync(PuddingDataPaths paths, CancellationToken ct)
    {
        var agentDir = Directory.CreateDirectory(paths.AgentInstanceRoot("a"));
        var reference = Directory.CreateDirectory(Path.Combine(paths.WorkspaceRoot("test"), "agents", "a"));
        await File.WriteAllTextAsync(Path.Combine(agentDir.FullName, "manifest.json"),
            """{"agentInstanceId":"a","workspaceId":"test","templateId":"sample","avatarUrl":"/avatar.png"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(reference.FullName, "ref.json"),
            """{"agentInstanceId":"a","workspaceId":"test","isEnabled":true}""", ct);
    }

    [Theory]
    [InlineData("Offline")]
    [InlineData("Revoked")]
    [InlineData("Online")]
    public async Task ForceUnbindOnlyReleasesAnUnavailableNodeForAnAdmin(string state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory("pudding-force-unbind-");
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            await using var app = CreateNodeHost(root, port, enabled: true);
            await app.StartAsync(ct);
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            await CreateAgentAsync(paths, ct);
            var control = app.Services.GetRequiredService<NodeControl>();
            var bindings = app.Services.GetRequiredService<INodeBindings>();
            using var channel = GrpcChannel.ForAddress(app.Services.GetRequiredService<NodeEndpoint>().Url);
            var client = new Wire.NodeChannel.NodeChannelClient(channel);
            var reply = await client.JoinAsync(new Wire.JoinRequest
            {
                HardwareFingerprint = "unbind", Token = ByteString.CopyFrom(control.Invite("test").Token)
            }, cancellationToken: ct);
            using var stream = client.Connect(new Metadata { { "authorization", "Bearer " + reply.NodeToken.ToBase64() } },
                cancellationToken: ct);
            await stream.RequestStream.WriteAsync(new() { Hello = new() { Version = 1 } }, ct);
            Assert.True(await stream.ResponseStream.MoveNext(ct));
            var id = Assert.Single(control.List("test")).NodeId;
            bindings.BindNew("test", "a", id, true);

            const string route = "/api/workspaces/test/nodes";
            const string binding = route + "/agents/a";
            using var admin = app.GetTestClient();
            admin.DefaultRequestHeaders.Add("Test-Role", "admin");
            if (state == "Revoked")
                (await admin.PostAsync($"{route}/{id}/revoke", null, ct)).EnsureSuccessStatusCode();
            else
            {
                // Hold a real operation open, including across disconnect in the Offline case.
                await control.Resolve("test", "a")!.Shell.RunAsync(
                    new(PuddingExecution.Contracts.OperationId.New(), DateTimeOffset.UtcNow.AddMinutes(1)), "echo test", ".", ct);
                Assert.True(await stream.ResponseStream.MoveNext(ct));
                Assert.NotNull(stream.ResponseStream.Current.Lease);
                Assert.True(await stream.ResponseStream.MoveNext(ct));
                Assert.NotNull(stream.ResponseStream.Current.Execute);
                if (state == "Offline")
                {
                    await stream.RequestStream.CompleteAsync();
                    Assert.False(await stream.ResponseStream.MoveNext(ct));
                }
            }
            Assert.Equal(state, Assert.Single(control.List("test")).State);
            var force = new { nodeBinding = "local", force = true };
            using var member = app.GetTestClient();
            member.DefaultRequestHeaders.Add("Test-Role", "user");
            Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(binding, force, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await admin.PutAsJsonAsync("/api/workspaces/disabled/nodes/agents/a", force, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await admin.PutAsJsonAsync(binding, new { nodeBinding = id, force = true }, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,
                (await admin.PutAsJsonAsync(binding, new { nodeBinding = "local" }, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,
                (await admin.PutAsJsonAsync(binding, new { nodeBinding = "local", force = false }, ct)).StatusCode);
            Assert.Equal(id, bindings.AgentNode("test", "a"));
            var expected = state == "Online" ? HttpStatusCode.Conflict : HttpStatusCode.NoContent;
            Assert.Equal(expected, (await admin.PutAsJsonAsync(binding, force, ct)).StatusCode);
            Assert.Equal(state == "Online" ? id : "local", bindings.AgentNode("test", "a"));
            Assert.Equal(state == "Online" ? "a" : null, Assert.Single(control.List("test")).AgentId);
            Assert.Equal(state == "Online", control.Resolve("test", "a") != null);
            Assert.Equal(["force_unbind::a::400", $"force_unbind:{id}:a::{(int)expected}"],
                ReadManagementAudit(paths).Where(row => row.StartsWith("force_unbind:")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task NodeManagementReadsAndCancelRequireAnEnabledWorkspaceAndAdmin()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory("node-management-");
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            await using var app = CreateNodeHost(root, port, enabled: true);
            await app.StartAsync(ct);
            const string route = "/api/workspaces/test/nodes";
            var id = Guid.NewGuid().ToString();
            var ops = $"/{id}/operations";
            foreach (var (role, workspace) in new[] { ("user", "test"), ("admin", "disabled"), ("admin", "missing") })
            {
                using var client = app.GetTestClient();
                client.DefaultRequestHeaders.Add("Test-Role", role);
                var path = $"/api/workspaces/{workspace}/nodes";
                foreach (var suffix in new[] { "/audit", "/events", ops })
                {
                    using var response = await client.GetAsync(path + suffix, HttpCompletionOption.ResponseHeadersRead, ct);
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + ops + "/op/cancel", null, ct)).StatusCode);
            }
            using var admin = app.GetTestClient();
            admin.DefaultRequestHeaders.Add("Test-Role", "admin");
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(route + ops, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(route + ops + "/op/cancel", null, ct)).StatusCode);
            var control = app.Services.GetRequiredService<NodeControl>();
            control.AuditManagement("operator", "other", "override", id, "a", "t", 400);
            control.AuditManagement("operator", "test", "override", id, "a", "t", 204);
            control.AuditManagement("other", "test", "override", id, "a", "t", 409);
            var filter = route + $"/audit?nodeId={id}&action=override&taskId=t&actor=operator";
            using var responsePage = await admin.GetAsync(filter, ct);
            responsePage.EnsureSuccessStatusCode();
            Assert.True(responsePage.Headers.CacheControl!.NoStore);
            var page = await responsePage.Content.ReadFromJsonAsync<JsonElement>(ct);
            var entry = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(204, entry.GetProperty("status").GetInt32());
            Assert.Equal(["action", "actor", "agentId", "at", "id", "nodeId", "status", "taskId"],
                entry.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            foreach (var query in new[] { "from=2100-01-01T00:00:00Z", "to=2000-01-01T00:00:00Z", "cursor=1" })
                Assert.Empty((await admin.GetFromJsonAsync<JsonElement>(filter + "&" + query, ct))
                    .GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(filter + "&limit=101", ct)).StatusCode);
            await app.StopAsync(ct);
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
            await stream.RequestStream.WriteAsync(new() { Hello = new() { Version = 1, Facts =
            {
                new Wire.Capability { Key = "os", Value = "linux" },
                new Wire.Capability { Key = "private", Value = "private-fact" }
            } } }, ct);
            var generation = (await Next()).Generation;
            var listing = await http.GetFromJsonAsync<JsonElement>(route, ct);
            Assert.DoesNotContain("digest", listing.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-fact", listing.ToString());
            Assert.Equal("linux", listing.GetProperty("nodes")[0].GetProperty("capabilities").GetProperty("os").GetString());
            var id = listing.GetProperty("nodes")[0].GetProperty("nodeId").GetString()!;
            var node = route + "/" + id;
            using var detail = await http.GetAsync(node, ct);
            detail.EnsureSuccessStatusCode();
            Assert.True(detail.Headers.CacheControl!.NoStore);
            Assert.DoesNotContain("private-fact", await detail.Content.ReadAsStringAsync(ct));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/workspaces/other/nodes/" + id, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/workspaces/disabled/nodes/" + id, ct)).StatusCode);
            foreach (var suffix in new[] { "/ping", "/reprobe" })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/api/workspaces/other/nodes/" + id + suffix, null, ct)).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync(node + suffix, null, ct)).StatusCode);
            }
            (await http.PutAsJsonAsync(node + "/name", new { name = "Ubuntu" }, ct)).EnsureSuccessStatusCode();
            var bindings = app.Services.GetRequiredService<INodeBindings>();
            Assert.Throws<ArgumentException>(() => bindings.BindNew("test", "a", null, true));
            Assert.Throws<UnauthorizedAccessException>(() => bindings.BindNew("test", "a", id, false));
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            await CreateAgentAsync(paths, ct);
            (await http.PutAsJsonAsync(route + "/agents/a", new { nodeBinding = "local" }, ct)).EnsureSuccessStatusCode();
            (await http.PutAsJsonAsync(route + "/agents/a", new { nodeBinding = id }, ct)).EnsureSuccessStatusCode();
            (await http.PutAsJsonAsync(route + "/tasks/t", new { nodeOverride = id }, ct)).EnsureSuccessStatusCode();
            (await http.PutAsJsonAsync(route + "/tasks/t", new { nodeOverride = (string?)null }, ct)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.NotFound,
                (await http.PutAsJsonAsync(route + "/agents/missing", new { nodeBinding = id }, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await http.PutAsJsonAsync(route + "/tasks/t", new { nodeOverride = "invalid-private-value" }, ct)).StatusCode);
            using var member = app.GetTestClient();
            member.DefaultRequestHeaders.Add("Test-Role", "user");
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/workspaces/other/nodes", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(node, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(node + "/telemetry", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync(node + "/ping", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync(node + "/reprobe", null, ct)).StatusCode);
            var view = await member.GetFromJsonAsync<JsonElement>(route, ct);
            var item = Assert.Single(view.GetProperty("nodes").EnumerateArray());
            Assert.Equal(id, item.GetProperty("nodeId").GetString());
            Assert.Equal(["name", "nodeId", "selectable", "state"], item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal("local", bindings.AgentNode("test", "existing"));

            CliLaunch Route(string agent) => StudioRuntimeBridgeFactory.RouteCli(
                app.Services.GetRequiredService<NodeControl>(), new("test", agent, "u", "codex", "local.exe"),
                agent, null, "journal", TimeSpan.FromMinutes(1), "auto");
            Assert.IsType<HostedCliProcess>(Route("existing").Executor());
            var bound = Route("a");
            Assert.Equal(id, bound.Remote!.Lease.PrimaryNodeId.ToString());
            Assert.Null(bound.Executable);
            Assert.IsNotType<HostedCliProcess>(bound.Executor());

            var router = Assert.IsType<RemoteToolRouter>(app.Services.GetRequiredService<IRemoteToolRouter>());
            var firewall = new Mock<IAgentFirewall>();
            await AssertToolLocalitiesAsync(router, ct);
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
            Assert.Equal(HttpStatusCode.NotFound,
                (await http.GetAsync("/api/workspaces/other/nodes/" + id + "/operations", ct)).StatusCode);
            var audit = await http.GetFromJsonAsync<JsonElement>(route + "/audit?limit=2", ct);
            Assert.Equal(2, audit.GetProperty("items").GetArrayLength());
            Assert.True(audit.GetProperty("nextCursor").GetInt64() > 0);
            var all = await http.GetStringAsync(route + "/audit", ct);
            Assert.DoesNotContain(command.Split('\'')[1], all);
            Assert.DoesNotContain("invalid-private-value", all);
            using var events = await http.GetAsync(route + "/events", HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.Equal("text/event-stream", events.Content.Headers.ContentType!.MediaType);
            Assert.True(events.Headers.CacheControl!.NoStore);
            using var reader = new StreamReader(await events.Content.ReadAsStreamAsync(ct));
            Assert.Equal(": heartbeat", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));
            async Task CheckEvent(string type, string state, bool diskLow)
            {
                string? header;
                while ((header = await reader.ReadLineAsync(ct)) == ": heartbeat")
                    Assert.Equal("", await reader.ReadLineAsync(ct));
                Assert.Equal("event: " + type, header);
                var line = await reader.ReadLineAsync(ct);
                Assert.NotNull(line);
                Assert.StartsWith("data: ", line);
                var data = JsonSerializer.Deserialize<JsonElement>(line[6..]);
                Assert.Equal(["at", "dataDiskLow", "nodeId", "rootDiskLow", "state", "type"],
                    data.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.Equal(id, data.GetProperty("nodeId").GetString());
                Assert.Equal(state, data.GetProperty("state").GetString());
                Assert.Equal(diskLow, data.GetProperty("dataDiskLow").GetBoolean());
                Assert.Equal("", await reader.ReadLineAsync(ct));
            }
            await stream.RequestStream.WriteAsync(new()
                { Generation = generation, Heartbeat = new() { Metrics = new() { DiskFreeBytes = 0 } } }, ct);
            await CheckEvent("node.disk_low", "Online", true);
            (await http.PutAsJsonAsync(node + "/drain", new { draining = true }, ct)).EnsureSuccessStatusCode();
            await CheckEvent("node.state_changed", "Draining", false);
            Assert.Throws<NodeUnavailableException>(() => Route("a"));
            Assert.Equal("node.busy", (await Invoke("shell", """{"command":"blocked"}""")).Status);
            (await http.PostAsync(node + "/revoke", null, ct)).EnsureSuccessStatusCode();
            await CheckEvent("node.state_changed", "Revoked", false);
            events.Dispose();
            AssertManagementAudit(paths, id, command.Split('\'')[1]);
            Assert.Equal("node.revoked", (await Invoke("file_read", """{"path":"x"}""")).Status);
            local.Verify(x => x.ExecuteAsync(It.IsAny<ToolExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            await app.StopAsync(ct);
        }
        finally { root.Delete(true); }
    }

    private static async Task AssertToolLocalitiesAsync(IRemoteToolRouter router, CancellationToken ct)
    {
        var request = new ToolExecutionRequest
        {
            Context = new() { WorkspaceId = "test", AgentInstanceId = "a", SessionId = "s" },
            ToolCallId = "check-location", ArgumentsJson = "{}"
        };
        static ToolDescriptor Tool(string id, ToolCategory category = ToolCategory.Query) =>
            new() { ToolId = id, Name = id, Description = id, Category = category };

        foreach (var id in new[] { "agent_state", "agent_skill", "skill_hub", "plugin_import", "asr", "image_reader",
                     "list_panels", "read_panel", "render_panel", "clear_panel", "preview_document" })
        {
            var tool = Tool(id, ToolCategory.FileSystem);
            Assert.Equal(ToolExecutionLocality.ControlPlaneOnly, ToolExecutionLocalityMap.Resolve(tool));
            Assert.Null(await router.TryExecuteAsync(tool, request, ct));
        }
        foreach (var id in new[] { "browser_context", "computer_step", "screen_capture" })
        {
            var tool = Tool(id, ToolCategory.FileSystem);
            Assert.Equal(ToolExecutionLocality.CapabilitySideRoute, ToolExecutionLocalityMap.Resolve(tool));
            Assert.Null(await router.TryExecuteAsync(tool, request, ct));
        }
        foreach (var id in new[] { "search_grep", "workspace_open", "workspace_search", "code_outline", "code_summary",
                     "project_map", "code_symbol_search", "code_explore", "code_callers", "code_callees", "code_impact",
                     "code_index_status", "code_index_list_projects", "code_index_register_project",
                     "code_index_unregister_project", "security_scan", "decompile_inspect", "openssl" })
        {
            var tool = Tool(id, id is "security_scan" or "decompile_inspect" or "openssl"
                ? ToolCategory.Security : ToolCategory.Query);
            foreach (var descriptor in new[] { tool, tool with { SourceKind = "Plugin", IsHostExport = true } })
            {
                var denied = await router.TryExecuteAsync(descriptor, request, ct);
                Assert.NotNull(denied);
                Assert.False(denied.Success);
                Assert.Equal("node.tool_unsupported", denied.Status);
                Assert.Contains(id, denied.Error);
                Assert.Null(denied.RemoteEvidence);
            }
        }
        foreach (var (id, json) in new[]
        {
            ("file_write", """{"path":"x","content":"private-value","append":true}"""),
            ("list_dir", """{"recursive":true}"""), ("shell", """{"command":"private-value","shell":"pwsh"}"""),
            ("git_diff", """{"staged":true}"""), ("file_patch", """{"scope_start_line":1}"""),
            ("file_patch", """{"patches":[null]}"""), ("git_push", """{"branch":"main","remote":"origin"}""")
        })
        {
            var denied = await router.TryExecuteAsync(Tool(id), request with { ArgumentsJson = json }, ct);
            Assert.NotNull(denied);
            Assert.False(denied.Success);
            Assert.Equal("node.param_unsupported", denied.Status);
            Assert.DoesNotContain("private-value", denied.Error);
            Assert.Null(denied.RemoteEvidence);
        }
        Assert.Null(await router.TryExecuteAsync(Tool("search_grep"), request with
            { Context = request.Context with { AgentInstanceId = "unbound" } }, ct));
        var scoped = request.Context with { AgentInstanceId = "runtime", ConfigurationAgentInstanceId = "a" };
        Assert.Equal("node.tool_unsupported", (await router.TryExecuteAsync(Tool("search_grep"),
            request with { Context = scoped }, ct))?.Status);
        var mismatch = scoped with { ActiveTask = new()
        {
            WorkspaceId = "test", AgentId = "other", TaskId = "t", AssignmentId = "assignment",
            Origin = "task.manual", Priority = "p1", ExecutionWindow = "inherit"
        }};
        Assert.Equal("node.task_mismatch", (await router.TryExecuteAsync(Tool("file_read"),
            request with { Context = mismatch }, ct))?.Status);
        Assert.Equal("node.tool_unsupported", (await router.TryExecuteAsync(Tool("unclassified"), request, ct))?.Status);
        Assert.Null(await router.TryExecuteAsync(Tool("file_read") with { SourceKind = "Plugin" }, request, ct));
    }

    private static List<string> ReadManagementAudit(PuddingDataPaths paths)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(paths.DatabasesRoot, "execution_nodes.sqlite"),
            Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var db = new SqliteConnection(connection.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT at_ms,actor,action,node,agent,task,status FROM node_management_audit WHERE workspace='test' ORDER BY id";
        using var rows = cmd.ExecuteReader();
        var results = new List<string>();
        while (rows.Read())
        {
            Assert.True(rows.GetInt64(0) > 0);
            Assert.Equal("operator", rows.GetString(1));
            results.Add($"{rows[2]}:{rows[3]}:{rows[4]}:{rows[5]}:{rows[6]}");
        }
        return results;
    }

    private static void AssertManagementAudit(PuddingDataPaths paths, string id, string pairingCode)
    {
        var results = ReadManagementAudit(paths);
        Assert.DoesNotContain(pairingCode, string.Join(",", results));
        Assert.Equal(["pair::::200", $"ping:{id}:::409", $"reprobe:{id}:::409", $"rename:{id}:::204", "bind:local:a::204", $"bind:{id}:a::204",
            $"override:{id}::t:204", "override:clear::t:204", $"bind:{id}:missing::404", "override:invalid::t:400",
            $"drain:{id}:::204", $"revoke:{id}:::204"], results);
    }
}
