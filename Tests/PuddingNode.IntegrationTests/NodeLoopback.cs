using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingAgent.Controllers;
using PuddingAgent.Services;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingNode.Control;
using PuddingNode.Tests;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingRuntime.Services.Tools;

namespace PuddingNode.IntegrationTests;

internal sealed class NodeLoopback : IAsyncDisposable
{
    private const string Workspace = "loopback", Agent = "worker";
    private const string Route = "/api/workspaces/" + Workspace + "/nodes";

    // Only the management API uses TestServer. Never expose the test identity on a socket.
    private sealed class LoopbackAdminAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers.ContainsKey("X-Loopback-Viewer") ? "viewer" : "admin";
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, role),
                new Claim(ClaimTypes.NameIdentifier, $"loopback-{role}")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("node-loopback-");
    private readonly WebApplication _app;
    private readonly List<Process> _processes = [];
    private HttpClient _api = null!;
    private string _invite = null!;
    private readonly string _transport;
    private readonly LoopbackCertificates? _certificates;
    private string Home => Path.Combine(_root.FullName, "node");
    public Process Node { get; private set; } = null!;
    public IServiceProvider Services => _app.Services;
    public HttpClient Api => _api;
    public PuddingDataPaths Paths => PuddingDataPaths.FromRoot(_root.FullName);
    private NodeControl Control => _app.Services.GetRequiredService<NodeControl>();
    public NodeView Current => Assert.Single(Control.List(Workspace));
    public RemoteNode Remote => Control.Resolve(Workspace, Agent)!;

    public NodeLoopback(TimeProvider? clock = null, string transport = "tls", bool audit = false)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration["Execution:DistributedNodes:Enabled"] = "true";
        builder.Configuration["Execution:DistributedNodes:ListenAddress"] = "127.0.0.1";
        builder.Configuration["Execution:DistributedNodes:Port"] = port.ToString();
        _transport = transport;
        // Omit both transport switches for TLS to check the actual product defaults.
        if (transport != "tls") builder.Configuration["Execution:DistributedNodes:Transport"] = transport;
        if (transport == "plain") builder.Configuration["Execution:DistributedNodes:AllowPlain"] = "true";
        else
        {
            _certificates = new(_root.FullName);
            builder.Configuration["Execution:DistributedNodes:ServerPfx"] = _certificates.Server;
            if (transport == "mtls")
                builder.Configuration["Execution:DistributedNodes:ClientCaPfx"] = _certificates.SigningRoot;
        }
        var paths = PuddingDataPaths.FromRoot(_root.FullName);
        builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(
            $"Data Source={Path.Combine(_root.FullName, "platform.db")};Pooling=False"));
        builder.Services.AddDistributedNodes(builder.Configuration, paths);
        if (clock != null)
            builder.Services.AddSingleton(sp => new NodeControl(Path.Combine(paths.DatabasesRoot, "execution_nodes.sqlite"),
                clock, sp.GetRequiredService<ILogger<NodeControl>>(), sp.GetRequiredService<NodeEndpoint>(), WorkspaceTextPatch.Prepare));
        builder.Services.AddAuthentication("Bearer")
            .AddScheme<AuthenticationSchemeOptions, LoopbackAdminAuthentication>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        var controllers = builder.Services.AddControllers().AddApplicationPart(typeof(DistributedNodesController).Assembly);
        if (audit) controllers.AddApplicationPart(typeof(TelemetryMetricsController).Assembly);
        _app = builder.Build();
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.Database.EnsureCreated();
        db.AppUsers.Add(new() { UserId = "loopback-admin", UserType = UserType.Admin });
        db.Workspaces.Add(new() { WorkspaceId = Workspace, Slug = Workspace, Team = new() { TeamId = "loopback" } });
        db.SaveChanges();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
    }

    public async Task<NodeView> StartAsync(CancellationToken ct, ulong minimumGeneration = 1)
    {
        await _app.StartAsync(ct);
        _api = _app.GetTestClient();
        using var response = await _api.PostAsync(Route + "/pair", null, ct);
        response.EnsureSuccessStatusCode();
        var pair = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        // Do not execute, print or put the returned command (including the code) in argv.
        var command = pair.GetProperty("joinCommand").GetString()!;
        var endpoint = _app.Services.GetRequiredService<NodeEndpoint>();
        Assert.True(command.EndsWith($"--transport {_transport} --endpoint {endpoint.Url} --token-stdin", StringComparison.Ordinal),
            "Pairing command must point to the dedicated node listener and accept the code via stdin.");
        _invite = command.Split('\'')[1];
        if (_certificates != null)
        {
            // A different CA must fail before Join. The same invitation must still work on the trusted channel.
            var wrong = new LoopbackCertificates(_root.CreateSubdirectory("untrusted").FullName);
            var rejected = await LaunchAsync(Path.Combine(_root.FullName, "bad-root"), true, ct, wrong.PublicRoot);
            await rejected.WaitForExitAsync(ct);
            Assert.Equal(1, rejected.ExitCode);
            Assert.Empty(Control.List(Workspace));
        }
        Node = await LaunchAsync(Home, false, ct);
        await WaitUntilAsync(() => Control.List(Workspace) is [{ State: "Online" } active] &&
            active.Generation >= minimumGeneration && Logged("Connected"), ct);
        var listing = await _api.GetFromJsonAsync<JsonElement>(Route, ct);
        var node = Assert.Single(listing.GetProperty("nodes").EnumerateArray());
        Assert.Equal("Online", node.GetProperty("state").GetString());
        var id = node.GetProperty("nodeId").GetString()!;
        _app.Services.GetRequiredService<INodeBindings>().BindNew(Workspace, Agent, id, true);
        return Current;
    }

    public Task<JsonElement> DetailsAsync(string suffix, CancellationToken ct) =>
        _api.GetFromJsonAsync<JsonElement>(Route + "/" + Current.NodeId + suffix, ct);

    public Task<JsonElement> AuditAsync(CancellationToken ct) =>
        _api.GetFromJsonAsync<JsonElement>(Route + "/audit?action=cancelop&actor=loopback-admin", ct);

    public Task<HttpResponseMessage> ProbeAsync(string action, CancellationToken ct) =>
        _api.PostAsync(Route + "/" + Current.NodeId + "/" + action, null, ct);

    public Task<Process> ReplayInviteAsync(CancellationToken ct) =>
        LaunchAsync(Path.Combine(_root.FullName, "replay"), true, ct);

    private async Task<Process> LaunchAsync(string home, bool enrollOnly, CancellationToken ct, string? ca = null)
    {
        string exe = OperatingSystem.IsWindows() ? "pudding-noded.exe" : "pudding-noded";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "node", exe))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root.FullName,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--data-dir", home, "--endpoint", _app.Services.GetRequiredService<NodeEndpoint>().Url,
                "--token-stdin" }
        };
        if (_transport != "tls")
        {
            start.ArgumentList.Add("--transport");
            start.ArgumentList.Add(_transport);
        }
        if (_certificates != null)
        {
            start.ArgumentList.Add("--ca");
            start.ArgumentList.Add(ca ?? _certificates.PublicRoot);
        }
        if (enrollOnly) start.ArgumentList.Add("--enroll-only");
        // The suite also runs inside Git hooks. Never inherit their repository or index.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_root.FullName, ".gitconfig");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        var process = Process.Start(start)!;
        _processes.Add(process);
        await process.StandardInput.WriteLineAsync(_invite.AsMemory(), ct);
        process.StandardInput.Close();
        return process;
    }

    public bool Logged(string message)
    {
        var file = Directory.EnumerateFiles(Home, "pudding-noded-*.log").SingleOrDefault();
        if (file == null) return false;
        using var input = new StreamReader(File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return input.ReadToEnd().Contains(message, StringComparison.Ordinal);
    }

    public async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            if (Node.HasExited)
                throw new InvalidOperationException($"Node exited ({Node.ExitCode}): {await Node.StandardError.ReadToEndAsync(ct)}");
            await Task.Delay(20, ct);
        }
    }

    public async Task<string> ToolAsync(string tool, object arguments, CancellationToken ct)
    {
        var router = _app.Services.GetRequiredService<IRemoteToolRouter>();
        var result = await router.TryExecuteAsync(new ToolDescriptor { ToolId = tool, Name = tool, Description = tool },
            new ToolExecutionRequest
            {
                ToolCallId = Guid.NewGuid().ToString("N"), ArgumentsJson = JsonSerializer.Serialize(arguments),
                Context = new() { WorkspaceId = Workspace, AgentInstanceId = Agent, SessionId = "loopback" }
            }, ct);
        Assert.NotNull(result);
        Assert.True(result.Success, $"{tool}: {result.Error} {result.Output}");
        return result.Output;
    }

    public async Task RevokeAsync(string id, CancellationToken ct)
    {
        using var response = await _api.PostAsync($"{Route}/{id}/revoke", null, ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var process in _processes)
            {
                using (process)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
        finally
        {
            _api?.Dispose();
            await _app.DisposeAsync();
            // Windows may briefly retain the node journal after process exit. Only retry sharing violations.
            for (int attempt = 0; ; attempt++)
            {
                try { _root.Delete(recursive: true); break; }
                catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 32 && attempt < 5)
                {
                    await Task.Delay(50 << attempt);
                }
            }
        }
    }
}
