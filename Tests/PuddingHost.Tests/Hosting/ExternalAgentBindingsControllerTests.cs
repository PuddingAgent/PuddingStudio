using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingMcpHub;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingHost.Tests.Hosting;

public sealed class ExternalAgentBindingsControllerTests : IAsyncLifetime
{
    private const string Owner = "manager";
    private const string Home = "/api/workspaces/home/mcp-bindings";
    private const string Other = "/api/workspaces/other/mcp-bindings";
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private WebApplication app = null!;
    private HttpClient client = null!;
    private ExternalAgentBindingStore store = null!;

    [Fact]
    public async Task ManagerOfBothWorkspaces_CannotReadResetOrDeleteThroughOtherWorkspace()
    {
        var issue = store.Create("home", Owner, new());
        var id = issue.Binding.AgentId;
        var foreign = $"{Other}/{id}";

        var homeBindings = await client.GetFromJsonAsync<ExternalAgentBinding[]>(Home);
        var otherBindings = await client.GetFromJsonAsync<ExternalAgentBinding[]>(Other);
        Assert.Equal(id, Assert.Single(homeBindings!).AgentId);
        Assert.Empty(otherBindings!);
        await AssertStatusAsync(HttpMethod.Get, $"{Home}/{id}/connection", HttpStatusCode.OK);
        await AssertStatusAsync(HttpMethod.Get, foreign, HttpStatusCode.NotFound);
        await AssertStatusAsync(HttpMethod.Get, $"{foreign}/connection", HttpStatusCode.NotFound);
        await AssertStatusAsync(HttpMethod.Post, $"{foreign}/reset", HttpStatusCode.NotFound);
        await AssertStatusAsync(HttpMethod.Delete, foreign, HttpStatusCode.NotFound);

        await AssertStatusAsync(HttpMethod.Get, $"{Home}/{id}", HttpStatusCode.OK);
        Assert.True((await store.AuthenticateAsync(issue.TokenOnce)).Succeeded);
    }

    [Fact]
    public async Task WorkspaceWithoutManageAccess_ForbidsEvenBindingOwner()
    {
        var issue = store.Create("read-only", Owner, new());
        var path = $"/api/workspaces/read-only/mcp-bindings/{issue.Binding.AgentId}";

        await AssertStatusAsync(HttpMethod.Get, path, HttpStatusCode.Forbidden);
        await AssertStatusAsync(HttpMethod.Delete, path, HttpStatusCode.Forbidden);
        Assert.True((await store.AuthenticateAsync(issue.TokenOnce)).Succeeded);
    }

    [Fact]
    public async Task FreezingWorkspace_BlocksManagementAndPreservesCredential()
    {
        var issue = store.Create("home", Owner, new());
        var path = $"{Home}/{issue.Binding.AgentId}";
        await AssertStatusAsync(HttpMethod.Get, path, HttpStatusCode.OK);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "home");
            workspace.IsFrozen = true;
            await db.SaveChangesAsync();
        }

        await AssertStatusAsync(HttpMethod.Get, Home, HttpStatusCode.Forbidden);
        await AssertStatusAsync(HttpMethod.Get, path, HttpStatusCode.Forbidden);
        await AssertStatusAsync(HttpMethod.Post, $"{path}/reset", HttpStatusCode.Forbidden);
        await AssertStatusAsync(HttpMethod.Delete, path, HttpStatusCode.Forbidden);
        Assert.True((await store.AuthenticateAsync(issue.TokenOnce)).Succeeded);
    }

    [Fact]
    public async Task Delete_ReturnsEmpty204InvalidatesCredentialAndThenReturns404()
    {
        var issue = store.Create("home", Owner, new());
        var path = $"{Home}/{issue.Binding.AgentId}";
        Assert.True((await store.AuthenticateAsync(issue.TokenOnce)).Succeeded);

        using var deleted = await client.DeleteAsync(path);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsByteArrayAsync());
        Assert.False((await store.AuthenticateAsync(issue.TokenOnce)).Succeeded);
        await AssertStatusAsync(HttpMethod.Get, path, HttpStatusCode.NotFound);
        await AssertStatusAsync(HttpMethod.Delete, path, HttpStatusCode.NotFound);
    }

    private async Task AssertStatusAsync(HttpMethod method, string path, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, path);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        store = new ExternalAgentBindingStore(Path.Combine(root, "bindings.json"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(connection));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ILocalHubAddress>(new OfflineHubAddress());
        builder.Services.AddControllers().AddApplicationPart(typeof(ExternalAgentBindingsController).Assembly);
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, BindingOwnerAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        app = builder.Build();
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            return next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.AppUsers.Add(new() { UserId = Owner, Username = Owner, Email = "manager@example.test" });
        var team = new TeamEntity { TeamId = "team", Name = "Test" };
        foreach (var id in new[] { "home", "other", "read-only" })
            db.Workspaces.Add(new()
            {
                WorkspaceId = id, Slug = id, Name = id, Team = team,
                CompanySharingEnabled = true,
                CompanyAccessPolicy = id == "read-only" ? WorkspaceAccessPolicy.ReadOnly : WorkspaceAccessPolicy.Manage
            });
        await db.SaveChangesAsync();
        await app.StartAsync();
        client = app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        client?.Dispose();
        if (app != null) await app.DisposeAsync();
        await connection.DisposeAsync();
        Directory.Delete(root, true);
    }

    private sealed class OfflineHubAddress : ILocalHubAddress
    {
        public Uri? BaseAddress => null;
    }

    private sealed class BindingOwnerAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Owner)], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }
}
