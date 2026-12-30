using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PuddingChatScope;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Security;
using PuddingPlatform.Security;

namespace PuddingPlatform.IntegrationTests;

[TestClass]
public sealed partial class WorkspaceAuthorizationTests
{
    private const string Root = "/api/workspaces/default";
    private readonly string _data = Path.Combine(Path.GetTempPath(), "workspace-acl-" + Guid.NewGuid().ToString("N"));
    // Keep each fixture's named in-memory database alive, but give concurrent HTTP requests separate connections.
    private readonly SqliteConnection _connection =
        new($"Data Source=workspace-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
    private IHost _server = null!;
    private HttpClient _client = null!;
    private PlatformDbContext _db = null!;
    private readonly Mock<ISessionRepository> _sessions = new();
    private readonly Mock<ISubmitTurnHandler> _turns = new();

    [TestInitialize]
    public async Task Setup()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(_connection.ConnectionString).Options;
        _db = new PlatformDbContext(options);
        await _db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        var workspace = await _db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        workspace.Name = "private workspace";
        workspace.CompanyAccessPolicy = WorkspaceAccessPolicy.ReadOnly;
        workspace.TeamAccessPolicy = WorkspaceAccessPolicy.Write;
        _db.Workspaces.Add(new WorkspaceEntity
        {
            WorkspaceId = "secret", Slug = "secret", Name = "private project", ProjectBasePath = "private path",
            TeamEntityId = 1, TeamAccessPolicy = WorkspaceAccessPolicy.None
        });
        foreach (var id in new[] { "Admin", "Manage", "Write", "ReadOnly", "UserNone", "company", "disabled" })
        {
            var user = new AppUserEntity
            {
                UserId = id, Username = id, Email = id + "@example.test", PasswordHash = "private hash",
                TokenVersion = "test-version",
                UserType = id == "Admin" ? UserType.Admin : UserType.SimpleUser, IsEnabled = id != "disabled"
            };
            _db.AppUsers.Add(user);
            if (id != "company") _db.TeamMembers.Add(new TeamMemberEntity { TeamEntityId = 1, User = user });
            if (id is not ("Write" or "company"))
                _db.WorkspaceMembers.Add(new WorkspaceMemberEntity
                {
                    Workspace = workspace, User = user,
                    AccessLevel = id switch
                    {
                        "Manage" or "disabled" => WorkspaceAccessPolicy.Manage,
                        "ReadOnly" => WorkspaceAccessPolicy.ReadOnly,
                        _ => WorkspaceAccessPolicy.None
                    }
                });
        }
        _db.ConversationCatalogs.AddRange(
            new ConversationCatalogEntity { ConversationId = "history", WorkspaceId = "default", AgentId = "agent" },
            new ConversationCatalogEntity { ConversationId = "foreign", WorkspaceId = "secret", AgentId = "foreign-agent" });
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity { TaskId = "foreign-task", WorkspaceId = "secret", Title = "private task" });
        _db.EventQueue.AddRange(
            new EventQueueEntity { EventId = "mine", WorkspaceId = "default", CausationId = "other" },
            new EventQueueEntity { EventId = "other", WorkspaceId = "secret", Payload = "private payload" });
        await _db.SaveChangesAsync();
        _sessions.Setup(r => r.CreateAsync(It.IsAny<SessionRecord>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SessionRecord record, CancellationToken _) => record);
        _sessions.Setup(r => r.QueryAsync(null, null, "default", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _turns.Setup(h => h.HandleAsync(It.IsAny<SubmitTurnCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcceptanceResult { ConversationId = "history", AcceptedSequence = 1, MessageId = "m", CommandIds = [], TurnIds = [] });
        _server = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services =>
        {
            services.AddLogging();
            services.AddSingleton<ILogger<WorkspaceGitHubApiController>>(_githubAudit);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, TestIdentity>("Bearer",
                options => options.ForwardDefaultSelector = context => context.Request.Headers.ContainsKey("Test-External")
                    ? ExternalAccessTokenAuthentication.Scheme : WorkspaceDownloadAuthentication.Forward(context))
                .AddWorkspaceDownloadTickets()
                .AddScheme<AuthenticationSchemeOptions, TestIdentity>(ExternalAccessTokenAuthentication.Scheme, _ => { });
            services.AddSingleton<IAuthorizationMiddlewareResultHandler, WorkspaceAuthorizationResultHandler>();
            services.AddAuthorization();
            services.AddSingleton<IDbContextFactory<PlatformDbContext>>(new PlatformDbContextFactory(options));
            services.AddScoped(_ => new PlatformDbContext(options));
            services.AddPlatformQueries();
            services.AddSingleton<VisionArtifactStorageService>();
            services.AddScoped<SqliteWorkspaceTaskStore>();
            services.AddScoped<ITaskStore>(sp => sp.GetRequiredService<SqliteWorkspaceTaskStore>());
            services.AddScoped<TaskCommandService>();
            services.AddScoped<ITaskChecklistStore, TaskChecklistStore>();
            services.AddScoped<ITaskConversionService, TaskConversionService>();
            services.AddScoped<WorkspaceRoomParticipantProvider>();
            services.AddSingleton(_sessions.Object);
            services.AddSingleton(_turns.Object);
            services.AddSingleton(Mock.Of<IScopedChatSessionService>());
            services.AddSingleton(Mock.Of<IAgentAccessLevelService>(a => a.Get("file-agent") == AgentAccessLevelState.Default));
            services.AddSingleton<AgentAvatarCatalog>();
            services.AddSingleton(new PuddingDataPaths { DataRoot = _data });
            services.AddScoped(sp => new WorkspaceAgentFileService(sp.GetRequiredService<PuddingDataPaths>(),
                null!, sp.GetRequiredService<AgentAvatarCatalog>(), sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<WorkspaceAgentFileService>>()));
            services.AddScoped<IWorkspaceAgentCatalog>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
            services.AddScoped<IAgentChannelBinder>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
            services.AddScoped<ChannelConfigurationFileService>();
            services.AddScoped<WorkspacePathValidator>();
            services.AddScoped<WorkspaceFileBrowserFactory>();
            services.AddScoped<WorkspaceGitReader>();
            services.AddSingleton<PuddingGit.IGitHubCommandExecutor>(_github);
            services.AddSingleton<PuddingGit.GitHubReader>();
            services.AddScoped<TaskGitHubIssues>();
            services.AddSingleton<PuddingWorkspaceIsolation.Contracts.IWorkspaceIsolationManager,
                PuddingWorkspaceIsolation.WorkspaceIsolationManager>();
            services.AddSingleton<PuddingPlatform.Services.Agents.TaskCrewWorktrees>();
            services.AddHttpClient<PlatformApiClient>();
            services.AddScoped<SessionTitleService>();
            services.AddScoped<SessionRedirectStore>();
            services.AddScoped<PuddingPlatform.Services.AgentChat.AgentMainSessionResolver>();
            services.AddScoped<ScopedChatAccess>();
            services.AddScoped<ScopedChatAccessFilter>();
            services.AddControllers(o => o.Filters.Add<WorkspaceRouteAuthorizationFilter>(-3000))
                .AddApplicationPart(typeof(WorkspaceApiController).Assembly)
                .AddApplicationPart(typeof(AccessProbeController).Assembly);
        }).Configure(app =>
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(e => e.MapControllers());
        })).StartAsync();
        _client = _server.GetTestClient();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _client?.Dispose();
        _server?.Dispose();
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(_data))
        {
            // Git object files in the disposable test workspace can be read-only on Windows.
            foreach (var file in Directory.EnumerateFiles(_data, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_data, true);
        }
    }

    private void As(string user)
    {
        _client.DefaultRequestHeaders.Remove("Test-Subject");
        _client.DefaultRequestHeaders.Add("Test-Subject", user);
    }

    [TestMethod]
    [DataRow("UserNone")]
    [DataRow("company")]
    [DataRow("disabled")]
    public async Task FileBrowser_NoReadGrantDeniesBothRoutesBeforePathChecks(string actor)
    {
        As(actor);
        await Check(await _client.GetAsync(Root + "/files/tree?path=.."), false, default);
        await Check(await _client.GetAsync(Root + "/files/lines?path=test.txt&startLine=1&endLine=1"), false, default);
    }

    [TestMethod]
    public async Task FileBrowser_ReferencesRoundTripAndRequireCurrentGrantAndVersion()
    {
        As("ReadOnly");
        var root = _server.Services.GetRequiredService<PuddingDataPaths>().WorkspaceRoot("default");
        var src = Directory.CreateDirectory(Path.Combine(root, "src"));
        var file = Path.Combine(src.FullName, "sample.cs");
        await File.WriteAllTextAsync(file, "one\r\ntwo\r\nthree\n", System.Text.Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(src.FullName, "other.txt"), "other");
        Directory.CreateDirectory(Path.Combine(root, "agents"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));

        var tree = await _client.GetFromJsonAsync<JsonElement>(Root + "/files/tree");
        var folder = tree.GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual("src", folder.GetProperty("path").GetString());
        Assert.IsTrue(folder.GetProperty("isDirectory").GetBoolean());
        var rootId = tree.GetProperty("rootId").GetString();
        using var listing = await _client.GetAsync(Root + $"/files/tree?rootId={rootId}&path=src&filter=.CS&limit=1");
        Assert.AreEqual(HttpStatusCode.OK, listing.StatusCode);
        Assert.IsTrue(listing.Headers.CacheControl?.NoStore);
        var body = await listing.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_data, body);
        var item = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual(new FileInfo(file).Length, item.GetProperty("size").GetInt64());
        Assert.AreEqual(File.GetLastWriteTimeUtc(file), item.GetProperty("mtime").GetDateTimeOffset().UtcDateTime);
        Assert.IsTrue(item.GetProperty("canPreview").GetBoolean() && item.GetProperty("canReadLines").GetBoolean());
        var reference = item.GetProperty("resourceRef");
        Assert.AreEqual(rootId, reference.GetProperty("rootId").GetString());
        Assert.AreEqual("default", reference.GetProperty("workspaceId").GetString());
        Assert.AreEqual("file", reference.GetProperty("resourceType").GetString());
        Assert.AreEqual("src/sample.cs", reference.GetProperty("stableId").GetString());
        var version = reference.GetProperty("versionRef").GetString();
        var url = Root + $"/files/lines?rootId={rootId}&path=src/sample.cs&startLine=2&endLine=8";
        using var lines = await _client.GetAsync(url + "&versionRef=" + version);
        Assert.AreEqual(HttpStatusCode.OK, lines.StatusCode);
        Assert.IsTrue(lines.Headers.CacheControl?.NoStore);
        var response = await lines.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("two\nthree", response.GetProperty("content").GetString());
        Assert.AreEqual(3, response.GetProperty("totalLines").GetInt32());
        Assert.AreEqual(version, response.GetProperty("versionRef").GetString());
        var anchor = response.GetProperty("resourceRef").GetProperty("anchor");
        Assert.AreEqual(2, anchor.GetProperty("startLine").GetInt32());
        Assert.AreEqual(3, anchor.GetProperty("endLine").GetInt32());

        await File.WriteAllTextAsync(file, "new\nchanged");
        using var stale = await _client.GetAsync(url + "&versionRef=" + version);
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.DoesNotContain("changed", await stale.Content.ReadAsStringAsync());
        Assert.AreEqual("changed", (await _client.GetFromJsonAsync<JsonElement>(url)).GetProperty("content").GetString());
        var member = await _db.WorkspaceMembers.SingleAsync(m => m.User.UserId == "ReadOnly");
        member.AccessLevel = WorkspaceAccessPolicy.None;
        await _db.SaveChangesAsync();
        await Check(await _client.GetAsync(url + "&versionRef=" + version), false, default);
        await Check(await _client.GetAsync(Root + "/files/tree"), false, default);
    }

    [TestMethod]
    public async Task FileBrowser_RejectsEscapesInvalidRangesAndBinaryText()
    {
        As("ReadOnly");
        var root = _server.Services.GetRequiredService<PuddingDataPaths>().WorkspaceRoot("default");
        Directory.CreateDirectory(Path.Combine(root, "agents"));
        await File.WriteAllTextAsync(Path.Combine(root, "agents", "private.txt"), "private");
        await File.WriteAllTextAsync(Path.Combine(root, "test.txt"), "hello");
        await File.WriteAllBytesAsync(Path.Combine(root, "binary.txt"), [65, 0, 66]);
        await File.WriteAllBytesAsync(Path.Combine(root, "invalid.txt"), [0xff, 0xfe]);
        await File.WriteAllBytesAsync(Path.Combine(root, "large.txt"), new byte[DocumentPreviewPathPolicy.MaxContentBytes + 1]);
        await File.WriteAllBytesAsync(Path.Combine(root, "other.exe"), [42]);
        const string files = Root + "/files/";
        foreach (var (query, status) in new (string, int)[]
        {
            ("tree?path=..%2Foutside", 400), ("tree?path=agents", 404), ("tree?rootId=other", 409),
            ("tree?path=.git", 400), ("tree?limit=0", 400), ("tree?offset=-1", 400),
            ("lines?startLine=1&endLine=1&path=../outside.txt", 400),
            ("lines?startLine=1&endLine=1&path=agents/private.txt", 404),
            ("lines?startLine=1&endLine=1&path=missing.txt", 404),
            ("lines?startLine=0&endLine=1&path=test.txt", 400),
            ("lines?startLine=2&endLine=2&path=test.txt", 416),
            ("lines?startLine=1&endLine=1&path=test.txt&versionRef=", 400),
            ("lines?startLine=1&endLine=1&path=test.txt&versionRef=a&versionRef=b", 400),
            ("lines?startLine=1&endLine=1&path=binary.txt", 415),
            ("lines?startLine=1&endLine=1&path=invalid.txt", 415),
            ("lines?startLine=1&endLine=1&path=large.txt", 413),
            ("lines?startLine=1&endLine=1&path=other.exe", 415)
        })
        {
            using var response = await _client.GetAsync(files + query);
            Assert.AreEqual(status, (int)response.StatusCode, query);
            Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    [DataRow("Admin", 3)]
    [DataRow("Manage", 3)]
    [DataRow("Write", 2)]
    [DataRow("ReadOnly", 1)]
    [DataRow("UserNone", 0)]
    [DataRow("disabled", 0)]
    [DataRow("company", 0)]
    public async Task Matrix(string actor, int level)
    {
        As(actor);
        Assert.AreEqual((WorkspaceAccessPolicy)level, await WorkspaceAccessQuery.GetEffectiveAccessAsync(_db, "default", actor));
        var list = await _client.GetFromJsonAsync<JsonElement>("/api/workspaces");
        Assert.AreEqual(actor == "Admin" ? 2 : level == 0 ? 0 : 1, list.GetArrayLength());
        if (level > 0) Assert.AreEqual(actor, list[0].GetProperty("currentUserAccessLevel").GetString());
        foreach (var path in new[] { "/api/teams", "/api/teams/platform-team", "/api/teams/platform-team/workspaces" })
        {
            var text = await _client.GetStringAsync(path);
            if (actor != "Admin") Assert.DoesNotContain("private project", text);
            if (level == 0) Assert.DoesNotContain("private workspace", text);
        }
        foreach (var path in new[] { Root, Root + "/members", Root + "/agents", Root + "/workflows",
                     "/api/sessions?workspaceId=default", "/api/sessions/history", "/acl/agent/agent" })
            await Check(await _client.GetAsync(path), level >= 1, HttpStatusCode.OK);

        var paths = _server.Services.GetRequiredService<PuddingDataPaths>();
        var preview = Path.Combine(Directory.CreateDirectory(paths.WorkspaceRoot("default")).FullName, "sample.txt");
        await File.WriteAllTextAsync(preview, "test");
        await Check(await _client.GetAsync(Root + "/files/preview?path=" + Uri.EscapeDataString(preview)),
            level >= 1, HttpStatusCode.OK);
        var write = level >= 2;
        await Check(await _client.PostAsJsonAsync(Root + "/skills", new { name = "test", skillType = "test", isEnabled = false }),
            write, HttpStatusCode.Created, level == 1);
        await Check(await _client.PostAsJsonAsync(Root + "/channels", new { name = "test", providerId = "feishu",
            appId = "fixture", appSecret = "fixture-only", isEnabled = false }), write, HttpStatusCode.Created, level == 1);
        foreach (var path in new[] { Root + "/channels", Root + "/skills" })
        {
            var response = await _client.GetAsync(path);
            await Check(response, level >= 1, HttpStatusCode.OK);
            Assert.DoesNotContain("fixture-only", await response.Content.ReadAsStringAsync());
        }
        await Check(await _client.PostAsJsonAsync(Root + "/workflows", new { name = "test", status = "draft", isEnabled = true }),
            write, HttpStatusCode.Created, level == 1);
        await Check(await _client.PostAsJsonAsync("/api/sessions", new { workspaceId = "default", agentTemplateId = "test", title = "test" }),
            write, HttpStatusCode.Created, level == 1);
        _sessions.Verify(r => r.CreateAsync(It.Is<SessionRecord>(s => s.OwnerUserId == actor), It.IsAny<CancellationToken>()),
            write ? Times.Once() : Times.Never());
        var main = new SessionRecord
        {
            SessionId = "existing-main", WorkspaceId = "default", AgentTemplateId = "test", ChannelId = "admin",
            OwnerUserId = actor, PrincipalKind = "group", PrincipalId = "test-group", SessionRole = SessionRole.Main
        };
        _sessions.Setup(r => r.EnsureMainAsync("default", "group", "test-group", "test", actor, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(main);
        _sessions.Setup(r => r.GetAsync(main.SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(main);
        var restored = await _client.PostAsJsonAsync("/api/sessions/main",
            new { workspaceId = "default", principalKind = "group", principalId = "test-group", agentTemplateId = "test" });
        await Check(restored, write, HttpStatusCode.OK, level == 1);
        if (write) Assert.AreEqual(main.SessionId, (await restored.Content.ReadFromJsonAsync<SessionRecord>())!.SessionId);
        _sessions.Verify(r => r.EnsureMainAsync("default", "group", "test-group", "test", actor, null, It.IsAny<CancellationToken>()),
            write ? Times.Once() : Times.Never());
        await Check(await _client.PutAsJsonAsync("/api/sessions/existing-main/title", new { title = "renamed" }),
            write, HttpStatusCode.OK, level == 1);
        _sessions.Verify(r => r.UpdateAsync(It.Is<SessionRecord>(s => s.SessionId == main.SessionId && s.Title == "renamed"),
            It.IsAny<CancellationToken>()), write ? Times.Once() : Times.Never());

        using var turn = new HttpRequestMessage(HttpMethod.Post, "/api/v1/conversations/history/turns");
        turn.Headers.Add("X-Workspace-Id", "default");
        turn.Content = JsonContent.Create(new { clientRequestId = "r", clientMessageId = "m",
            recipients = new { type = "agent", agentIds = new[] { "agent" } }, content = new[] { new { type = "text", text = "hello" } } });
        await Check(await _client.SendAsync(turn), write, HttpStatusCode.Accepted, level == 1);
        _turns.Verify(h => h.HandleAsync(It.IsAny<SubmitTurnCommand>(), It.IsAny<CancellationToken>()),
            write ? Times.Once() : Times.Never());

        // The first turn can establish an ordinary conversation with a bound, authorized header.
        // Existing, foreign or reserved task conversations cannot be claimed this way.
        foreach (var id in new[] { "first-turn", "foreign", "tchat-unknown" })
        {
            using var first = new HttpRequestMessage(HttpMethod.Post, "/api/v1/conversations/" + id + "/turns");
            first.Headers.Add("X-Workspace-Id", "default");
            first.Content = JsonContent.Create(new { clientRequestId = "first", clientMessageId = "m2",
                recipients = new { type = "agent", agentIds = new[] { "agent" } },
                content = new[] { new { type = "text", text = "hello" } } });
            await Check(await _client.SendAsync(first), write && id == "first-turn", HttpStatusCode.Accepted,
                level == 1 && id == "first-turn");
        }
        _turns.Verify(h => h.HandleAsync(It.IsAny<SubmitTurnCommand>(), It.IsAny<CancellationToken>()), Times.Exactly(write ? 2 : 0));

        var manage = level >= 3;
        await Check(await _client.PutAsJsonAsync(Root, new { name = "edited", teamAccessPolicy = "Write",
            companyAccessPolicy = "ReadOnly", isEnabled = true }), manage, HttpStatusCode.OK, level == 1);
        await Check(await _client.PostAsync(Root + "/freeze", null), manage, HttpStatusCode.OK, level == 1);
        await Check(await _client.PostAsync(Root + "/unfreeze", null), manage, HttpStatusCode.OK, level == 1);
        var candidates = await _client.GetAsync(Root + "/member-candidates?q=Write");
        await Check(candidates, manage, HttpStatusCode.OK);
        if (manage)
        {
            var row = (await candidates.Content.ReadFromJsonAsync<JsonElement>())[0];
            CollectionAssert.AreEquivalent(new[] { "userId", "username", "displayName" }, row.EnumerateObject().Select(p => p.Name).ToArray());
        }
        var added = await _client.PostAsJsonAsync(Root + "/members", new { userId = "company", accessLevel = "Write" });
        await Check(added, manage, HttpStatusCode.OK, level == 1);
        var member = manage ? (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32() : 1;
        await Check(await _client.DeleteAsync(Root + "/members/" + member), manage, HttpStatusCode.NoContent, level == 1);
        if (actor != "Admin")
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.DeleteAsync("/api/workspaces/secret")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/api/workspaces", new { })).StatusCode);
        }
    }

    [TestMethod]
    public async Task MemberCandidates_ScopesEmptyAndFilteredQueriesToWorkspaceTeamExceptForAdmin()
    {
        var disabled = await _db.AppUsers.SingleAsync(u => u.UserId == "disabled");
        _db.WorkspaceMembers.Remove(await _db.WorkspaceMembers.SingleAsync(m => m.UserEntityId == disabled.Id));
        await _db.SaveChangesAsync();

        async Task<string[]> Candidates(string query)
        {
            var rows = await _client.GetFromJsonAsync<JsonElement[]>(Root + "/member-candidates" + query);
            return rows!.Select(row => row.GetProperty("userId").GetString()!).ToArray();
        }

        As("Manage");
        // Only Write is on this team, enabled and not already an explicit member.
        CollectionAssert.AreEqual(new[] { "Write" }, await Candidates(""));
        CollectionAssert.AreEqual(new[] { "Write" }, await Candidates("?q=%20Wr%20"));
        Assert.IsEmpty(await Candidates("?q=rite"));
        Assert.IsEmpty(await Candidates("?q=company"));
        Assert.IsEmpty(await Candidates("?q=disabled"));
        Assert.IsEmpty(await Candidates("?q=Manage"));

        As("Admin");
        CollectionAssert.AreEqual(new[] { "company" }, await Candidates("?q=company"));
        Assert.IsEmpty(await Candidates("?q=disabled"));
    }

    private static async Task Check(HttpResponseMessage response, bool allowed, HttpStatusCode success, bool readOnly = false)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(allowed ? success : HttpStatusCode.Forbidden, response.StatusCode, $"{response.RequestMessage?.RequestUri} {text}");
        if (allowed) return;
        var json = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.AreEqual(readOnly ? 4 : 3, json.EnumerateObject().Count());
        Assert.AreEqual("default", json.GetProperty("workspaceId").GetString());
        Assert.AreEqual(readOnly ? "workspace_write_denied" : "workspace_access_denied", json.GetProperty("code").GetString());
        Assert.AreEqual(readOnly ? "您在当前工作空间仅拥有只读权限" : "您没有该工作空间的访问权限", json.GetProperty("message").GetString());
        if (readOnly) Assert.AreEqual("Write", json.GetProperty("requiredLevel").GetString());
    }

    [TestMethod]
    public async Task ResourceOwnershipAndConflictingHints()
    {
        As("Manage");
        foreach (var path in new[] { "/api/sessions/foreign", "/api/sessions/foreign?workspaceId=default",
            "/acl/agent/foreign-agent?workspaceId=default", "/acl/task/foreign-task?workspaceId=default",
            "/acl/task/missing", "/api/sessions/missing", "/api/sessions/missing?workspaceId=default", Root + "?workspaceId=secret",
            "/api/sessions?workspaceId=default&workspaceId=secret", "/api/workspaces/secret/members",
            "/api/teams/workspaces/secret", "/api/workspaces/secret/agents/a/avatar", "/api/workspaces/secret/vision-artifacts/a" })
        {
            var response = await _client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, path);
            Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/acl/agent?workspaceId=default",
            new { agentId = "foreign-agent" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsJsonAsync("/acl/agent?workspaceId=default",
            new { agentId = "agent" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/api/sessions?workspaceId=default",
            new { workspaceId = "secret", agentTemplateId = "test" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsync("/api/workspaces/secret/freeze", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync("/acl/public/secret")).StatusCode);
    }

    [TestMethod]
    public async Task AgentResourcesDenyBeforeLookup()
    {
        As("UserNone");
        foreach (var (method, url) in new[] { ("GET", ""), ("GET", "/avatar"), ("GET", "/access-level"),
                 ("DELETE", ""), ("POST", "/freeze"), ("POST", "/unfreeze"), ("PUT", "/reasoning-effort") })
            await Check(await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), Root + "/agents/absent" + url)), false, default);
    }

    [TestMethod]
    public async Task TaskImages_UseWorkspacePermissionsForUploadAndInlineRead()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var images = Root + "/vision-artifacts";
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new("image/png");
        form.Add(file, "file", "screen.png");
        As("Write");
        var upload = await _client.PostAsync(images, form);
        Assert.AreEqual(HttpStatusCode.OK, upload.StatusCode, await upload.Content.ReadAsStringAsync());
        var id = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("artifactId").GetString();
        var src = images + "/" + id;
        var markdown = $"before ![screen]({src}) after";
        var created = await _client.PostAsJsonAsync(Root + "/tasks",
            new { title = "screenshots", description = markdown, acceptanceCriteria = markdown });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var task = Root + "/tasks/" + (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString();
        var comment = await _client.PostAsync(task + "/discussion",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["content"] = markdown }));
        Assert.AreEqual(HttpStatusCode.OK, comment.StatusCode, await comment.Content.ReadAsStringAsync());

        As("ReadOnly");
        var detail = await _client.GetFromJsonAsync<JsonElement>(task);
        Assert.AreEqual(markdown, detail.GetProperty("description").GetString());
        Assert.AreEqual(markdown, detail.GetProperty("acceptanceCriteria").GetString());
        Assert.Contains(markdown, await _client.GetStringAsync(task + "/discussion"));
        CollectionAssert.AreEqual(png, await _client.GetByteArrayAsync(src));
        await Check(await _client.PostAsync(images, form), false, default, true);
        var foreign = await _client.GetAsync("/api/workspaces/secret/vision-artifacts/" + id);
        Assert.AreEqual(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.AreEqual("secret", (await foreign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString());
        As("UserNone");
        await Check(await _client.GetAsync(src), false, default);
    }

    [TestMethod]
    public async Task WriterCanCreateDiscussAndCloseTaskReaderCanOnlyRead()
    {
        As("Write");
        var created = await _client.PostAsJsonAsync(Root + "/tasks", new { title = "test" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString();
        var url = Root + "/tasks/" + id;
        var post = await _client.PostAsync(url + "/discussion", new FormUrlEncodedContent(new Dictionary<string, string> { ["content"] = "hello" }));
        Assert.AreEqual(HttpStatusCode.OK, post.StatusCode, await post.Content.ReadAsStringAsync());
        As("ReadOnly");
        var detail = await _client.GetFromJsonAsync<JsonElement>(url);
        var command = new { expectedVersion = detail.GetProperty("version").GetInt32(), reason = "done" };
        await Check(await _client.PostAsJsonAsync(url + "/close", command), false, default, true);
        As("Write");
        await Check(await _client.PostAsJsonAsync(url + "/close", command), true, HttpStatusCode.OK);
    }

    [TestMethod]
    public async Task NoWorkspaceHintNeverWidensDiagnosticResults()
    {
        As("ReadOnly");
        var events = await _client.GetFromJsonAsync<JsonElement>("/api/diagnostics/events");
        Assert.AreEqual(1, events.GetProperty("totalCount").GetInt32());
        Assert.AreEqual("mine", events.GetProperty("events")[0].GetProperty("eventId").GetString());
        var chain = await _client.GetStringAsync("/api/diagnostics/events/mine/trace");
        Assert.DoesNotContain("private payload", chain);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/diagnostics/events/other/trace")).StatusCode);
        As("UserNone");
        events = await _client.GetFromJsonAsync<JsonElement>("/api/diagnostics/events");
        Assert.AreEqual(0, events.GetProperty("totalCount").GetInt32());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<JsonElement>("/api/sessions")).GetArrayLength());
    }

    [TestMethod]
    public async Task MethodDefaultsOverrideAndExternalScheme()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Root)).StatusCode);
        As("ReadOnly");
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Options, HttpMethod.Get })
            Assert.AreEqual(HttpStatusCode.OK, (await _client.SendAsync(new HttpRequestMessage(method, "/acl/default/verbs"))).StatusCode);
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            await Check(await _client.SendAsync(new HttpRequestMessage(method, "/acl/default/verbs")), false, default, true);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsync("/acl/default/search", null)).StatusCode);
        await Check(await _client.PutAsJsonAsync(Root + "/agents/a/access-level", new { }), false, default, true);
        As("UserNone");
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync("/acl/external/default")).StatusCode);
        await Check(await _client.GetAsync("/acl/default/verbs"), false, default);
        await Check(await _client.PostAsync("/acl/default/search", null), false, default);
    }

    [TestMethod]
    public async Task CompanySharingRequiresExplicitAdminOptInAndNeverOverridesIndividualGrants()
    {
        Task<HttpResponseMessage> Update(bool enabled) => _client.PutAsJsonAsync(Root,
            new { name = "workspace", teamAccessPolicy = "Write", companyAccessPolicy = "ReadOnly",
                companySharingEnabled = enabled, isEnabled = true });
        As("company");
        await Check(await _client.GetAsync(Root), false, default);
        As("Manage");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Update(true)).StatusCode);
        As("Admin");
        Assert.AreEqual(HttpStatusCode.OK, (await Update(true)).StatusCode);
        As("company");
        var visible = await _client.GetFromJsonAsync<JsonElement[]>("/api/workspaces");
        Assert.AreEqual("ReadOnly", visible!.Single().GetProperty("currentUserAccessLevel").GetString());
        Assert.IsTrue(visible!.Single().GetProperty("companySharingEnabled").GetBoolean());
        As("UserNone");
        await Check(await _client.GetAsync(Root), false, default);
        As("Admin");
        Assert.AreEqual(HttpStatusCode.OK, (await Update(false)).StatusCode);
        As("company");
        await Check(await _client.GetAsync(Root), false, default);
    }

    [TestMethod]
    public async Task MemberChangesApplyImmediatelyAndNeverGrantGlobalDirectoryControl()
    {
        As("Manage");
        var path = Path.Combine(_data, "new");
        var response = await _client.PutAsJsonAsync(Root, new { name = "changed", teamAccessPolicy = "Write",
            companyAccessPolicy = "ReadOnly", isEnabled = true, projectBasePath = path, createDirectoryIfMissing = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.IsFalse(Directory.Exists(path));
        var result = await _client.PostAsJsonAsync(Root + "/members", new { userId = "company", accessLevel = "999" });
        Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        var member = await _client.PostAsJsonAsync(Root + "/members", new { userId = "company", accessLevel = "ReadOnly" });
        var id = (await member.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        As("company");
        await Check(await _client.GetAsync(Root), true, HttpStatusCode.OK);
        As("Manage");
        Assert.AreEqual(HttpStatusCode.NoContent, (await _client.DeleteAsync(Root + "/members/" + id)).StatusCode);
        As("company");
        await Check(await _client.GetAsync(Root), false, default);
    }

    [TestMethod]
    public async Task FileBackedAgentHonorsWorkspaceAndVerb()
    {
        var paths = _server.Services.GetRequiredService<PuddingDataPaths>();
        var reference = paths.WorkspaceAgentRefFile("default", "file-agent");
        var manifest = Path.Combine(paths.AgentInstanceRoot("file-agent"), "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        await File.WriteAllTextAsync(reference, JsonSerializer.Serialize(new WorkspaceAgentRef
            { WorkspaceId = "default", AgentInstanceId = "file-agent", IsEnabled = true }, JsonSerializerOptions.Web));
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new AgentInstanceManifest
            { WorkspaceId = "default", AgentInstanceId = "file-agent", TemplateId = "general-assistant", IsEnabled = true },
            JsonSerializerOptions.Web));
        const string agent = Root + "/agents/file-agent";
        As("ReadOnly");
        await Check(await _client.GetAsync(agent), true, HttpStatusCode.OK);
        await Check(await _client.GetAsync(agent + "/access-level"), true, HttpStatusCode.OK);
        await Check(await _client.GetAsync("/acl/agent/file-agent"), true, HttpStatusCode.OK);
        await Check(await _client.PostAsync(agent + "/freeze", null), false, default, true);
        As("Write");
        await Check(await _client.PostAsync(agent + "/freeze", null), true, HttpStatusCode.OK);
        await Check(await _client.PostAsync(agent + "/unfreeze", null), true, HttpStatusCode.OK);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(Root + "/agents/foreign-agent/access-level")).StatusCode);
        As("UserNone");
        await Check(await _client.GetAsync("/acl/agent/file-agent"), false, default);
    }

    [TestMethod]
    public async Task EveryPlatformWorkspaceRouteDeniesBeforeBusinessCode()
    {
        As("UserNone");
        var controllers = new HashSet<Type>();
        var count = 0;
        var actions = _server.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items;
        foreach (var descriptor in actions.OfType<ControllerActionDescriptor>())
        {
            var template = descriptor.AttributeRouteInfo?.Template;
            if (descriptor.ControllerTypeInfo.Namespace != typeof(WorkspaceApiController).Namespace ||
                template == null || !template.Contains("{workspaceId}")) continue;
            Assert.IsFalse(descriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any(), template);
            var path = Regex.Replace(template.Replace("{workspaceId}", "default").Replace("{action}", descriptor.ActionName),
                @"\{[^}:]+(?::(?<constraint>[^}]+))?\}",
                m => m.Groups["constraint"].Value == "guid" ? "3f2504e0-4f89-11d3-9a0c-0305e82c3301" : "1");
            var methods = descriptor.ActionConstraints!.OfType<HttpMethodActionConstraint>().SelectMany(c => c.HttpMethods);
            foreach (var method in methods)
            {
                using var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/" + path));
                if (descriptor.ControllerTypeInfo.AsType() == typeof(TaskDeliverablesController))
                {
                    // These two evidence routes intentionally hide existence even from the global filter.
                    Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, $"{method} {template}");
                    var body = await response.Content.ReadAsStringAsync();
                    Assert.DoesNotContain("workspace_access_denied", body);
                    Assert.DoesNotContain("private workspace", body);
                }
                else
                {
                    Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, $"{method} {template}");
                    await Check(response, false, default);
                }
                controllers.Add(descriptor.ControllerTypeInfo.AsType());
                count++;
            }
        }
        Assert.IsGreaterThanOrEqualTo(40, controllers.Count);
        Console.WriteLine($"Denied {count} method/route pairs on {controllers.Count} workspace controllers.");
    }

    private sealed class TestIdentity(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var actor = Request.Headers["Test-Subject"].ToString();
            if (actor == "") return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor),
                new Claim(JwtTokenFactory.VersionClaim, "test-version"),
                new Claim(ClaimTypes.Role, actor == "Admin" ? "admin" : "user")],
                Request.Headers.ContainsKey("Test-External") ? ExternalAccessTokenAuthentication.Scheme : Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}

[ApiController, Authorize, Route("acl")]
public sealed class AccessProbeController : ControllerBase
{
    [AcceptVerbs("GET", "HEAD", "OPTIONS", "POST", "PATCH", "PUT", "DELETE", Route = "{workspaceId}/verbs")]
    public IActionResult Verbs(string workspaceId) => Ok();

    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly), HttpPost("{workspaceId}/search")]
    public IActionResult Search(string workspaceId) => Ok();

    [Authorize(AuthenticationSchemes = ExternalAccessTokenAuthentication.Scheme), HttpGet("external/{workspaceId}")]
    public IActionResult External(string workspaceId) => Ok();

    [HttpGet("task/{taskId}")]
    public IActionResult TaskById(string taskId) => Ok();

    [HttpGet("agent/{agentId}")]
    public IActionResult AgentById(string agentId) => Ok();

    public sealed record AgentRequest(string AgentId);

    [HttpPost("agent")]
    public IActionResult AgentByBody([FromBody] AgentRequest request) => Ok();

    [AllowAnonymous, HttpGet("public/{workspaceId}")]
    public IActionResult Public(string workspaceId) => Ok();
}
