using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingHost.Hosting;
using PuddingMcpHub;
using PuddingMcpServer;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingHost.Tests.Hosting;

public sealed class LocalMcpServerSettingsControllerTests
{
    private const string Endpoint = "/api/workspaces/test/mcp-server-settings";

    [Theory]
    [InlineData("192.0.2.17", "test-admin", HttpStatusCode.Forbidden)]
    [InlineData("127.0.0.1", "manager", HttpStatusCode.OK)]
    [InlineData("::1", "unknown", HttpStatusCode.Forbidden)]
    public async Task OnlyLocalAdminCanWrite(string address, string actor, HttpStatusCode readStatus)
    {
        await WithServerAsync(async (client, file) =>
        {
            using var read = await client.GetAsync(Endpoint);
            Assert.Equal(readStatus, read.StatusCode);
            using var write = await client.PutAsJsonAsync(Endpoint, new { port = 12345, bindAddress = "0.0.0.0" });
            Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
            Assert.False(File.Exists(file));
        }, address, actor);
    }

    [Fact]
    public void ReadsCidrsWithoutChangingDefaultBindAddress()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AllowedCidrs:0"] = "192.0.2.0/24"
        }).Build();
        var options = LocalMcpService.ReadOptions(config, NullLogger<LocalMcpService>.Instance);
        options.Validate();
        Assert.Equal("127.0.0.1", options.BindAddress);
        Assert.Equal("192.0.2.0/24", Assert.Single(options.AllowedCidrs));
        config["AllowedCidrs"] = "invalid";
        Assert.Throws<InvalidOperationException>(() =>
            LocalMcpService.ReadOptions(config, NullLogger<LocalMcpService>.Instance));
    }

    [Fact]
    public Task AddressOnlyChange_PersistsRestartsAndRestoresLoopback() => WithServerAsync(async (client, file) =>
    {
        var before = await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint);
        var port = before!.ActivePort!.Value;
        Assert.Equal("127.0.0.1", before.ActiveBindAddress);
        using var invalid = await client.PutAsJsonAsync(Endpoint, new { port, bindAddress = "*" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(before, await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint));
        Assert.False(File.Exists(file));

        using var open = await client.PutAsJsonAsync(Endpoint, new { port, bindAddress = "0.0.0.0" });
        open.EnsureSuccessStatusCode();
        var active = await open.Content.ReadFromJsonAsync<LocalHubEndpointSettings>();
        Assert.Equal("0.0.0.0", active!.ActiveBindAddress);
        Assert.Equal("0.0.0.0", active.BindAddress);
        Assert.Equal(port, active.ActivePort);
        Assert.Equal("127.0.0.1", new Uri(active.Url!).Host);
        var config = new ConfigurationBuilder().AddJsonFile(file).Build();
        var options = LocalMcpService.ReadOptions(config.GetSection("Pudding:LocalMcp"), NullLogger<LocalMcpService>.Instance);
        Assert.Equal("0.0.0.0", options.BindAddress);
        Assert.Equal(port, options.Port);
        using var portOnly = await client.PutAsJsonAsync(Endpoint, new { port });
        Assert.Equal(active, await portOnly.Content.ReadFromJsonAsync<LocalHubEndpointSettings>());
        using var close = await client.PutAsJsonAsync(Endpoint, new { port, bindAddress = "127.0.0.1" });
        close.EnsureSuccessStatusCode();
        Assert.Equal("127.0.0.1", (await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint))!.ActiveBindAddress);
        config.Reload();
        Assert.Equal("127.0.0.1", config["Pudding:LocalMcp:BindAddress"]);
    });

    [Fact]
    public Task ProxiedAdmin_CannotWidenListener() => WithServerAsync(async (client, file) =>
    {
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.2");
        using var write = await client.PutAsJsonAsync(Endpoint, new { port = 12345, bindAddress = "0.0.0.0" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.False(File.Exists(file));
    });

    [Fact]
    public Task Disabled_ReportsStateAndRejectsRebind() => WithServerAsync(async (client, file) =>
    {
        var settings = await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint);
        Assert.False(settings!.Enabled);
        Assert.False(settings.Listening);
        using var write = await client.PutAsJsonAsync(Endpoint, new { port = 12345 });
        Assert.Equal(HttpStatusCode.Conflict, write.StatusCode);
        Assert.False(File.Exists(file));
    }, enabled: false);

    [Fact]
    public Task Admin_InvalidPortConflictBadConfigThenSuccessfulRetry() => WithServerAsync(async (client, file) =>
    {
        var original = await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint);
        Assert.True(original!.Listening);
        using var invalid = await client.PutAsJsonAsync(Endpoint, new { port = 65536 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        using var conflict = await client.PutAsJsonAsync(Endpoint, new { port, bindAddress = "0.0.0.0" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(original, await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint));
        Assert.False(File.Exists(file));
        occupied.Stop();

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        const string malformed = """{"unrelated": badValue}""";
        await File.WriteAllTextAsync(file, malformed);
        using var broken = await client.PutAsJsonAsync(Endpoint, new { port, bindAddress = "0.0.0.0" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, broken.StatusCode);
        var error = await broken.Content.ReadAsStringAsync();
        Assert.DoesNotContain("badValue", error);
        Assert.DoesNotContain(file, error);
        Assert.Equal(malformed, await File.ReadAllTextAsync(file));
        Assert.Equal(original, await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint));

        await File.WriteAllTextAsync(file, """{/* comment */ "Other": 1,}""");
        using var success = await client.PutAsJsonAsync(Endpoint, new { port });
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        var updated = await success.Content.ReadFromJsonAsync<LocalHubEndpointSettings>();
        Assert.True(updated!.PortFromConfigFile);
        Assert.Equal(port, updated.Port);
        Assert.Equal(port, updated.ActivePort);
        Assert.Equal(updated, await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint));
    });

    [Fact]
    public Task WriteDenied_ReturnsConflictAndRemovesTemporaryFile() => WithServerAsync(async (client, file) =>
    {
        var original = await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint);
        // A directory at the destination prevents replacement even for elevated test processes.
        Directory.CreateDirectory(file);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var response = await client.PutAsJsonAsync(Endpoint, new { port });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(file, await response.Content.ReadAsStringAsync());
        Assert.Equal(original, await client.GetFromJsonAsync<LocalHubEndpointSettings>(Endpoint));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "system.json*"));
    });

    private static async Task WithServerAsync(Func<HttpClient, string, Task> test,
        string address = "127.0.0.1", string actor = "test-admin", bool enabled = true)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddPlatformQueries();
            builder.Services.AddControllers().AddApplicationPart(typeof(LocalMcpServerSettingsController).Assembly);
            builder.Services.AddAuthentication("test")
                .AddScheme<AuthenticationSchemeOptions, TestAuth>("test", o => o.ClaimsIssuer = actor);
            builder.Services.AddAuthorization();
            var runtime = new McpServerRuntime(new() { Port = 0 },
                new ExternalAgentBindingStore(paths.SystemConfigFile("bindings.json")), []);
            await using var listener = new LocalMcpService(runtime, new ConfigurationBuilder().Build(), paths,
                NullLogger<LocalMcpService>.Instance, enabled);
            builder.Services.AddSingleton<ILocalHubSettings>(listener);
            await using var app = builder.Build();
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
                return next(context);
            });
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Teams.Add(new() { Id = 73, Name = "Test", TeamId = "team" });
                db.Workspaces.Add(new() { WorkspaceId = "test", TeamEntityId = 73, Slug = "test", Name = "Test",
                    TeamAccessPolicy = WorkspaceAccessPolicy.Manage });
                db.AppUsers.Add(new() { UserId = "test-admin", Username = "test-admin", Email = "admin@example.test", UserType = UserType.Admin });
                db.TeamMembers.Add(new() { TeamEntityId = 73, User = new() { UserId = "manager", Username = "manager", Email = "manager@example.test" } });
                await db.SaveChangesAsync();
            }
            await listener.StartAsync(default);
            await app.StartAsync();
            using var client = app.GetTestClient();
            await test(client, paths.SystemConfigFile("system.json"));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Options.ClaimsIssuer!)], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }
}
