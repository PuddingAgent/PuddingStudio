using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.Tools;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Files;
using PuddingPlatform.Services.ReleaseCenter;

namespace PuddingPlatformTests.Services;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed class ArtifactCenterTests
{
    private const string Root = "/api/workspaces/ws/";
    private const string Files = Root + "artifacts";
    private const string Releases = Root + "releases";
    private readonly string home = Path.Combine(Path.GetTempPath(), "artifact-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] bytes = RandomNumberGenerator.GetBytes(170123);
    private readonly ArtifactTestClock clock = new();
    private WebApplication app = null!;
    private HttpClient client = null!;
    private PlatformDbContextFactory factory = null!;

    private sealed class ArtifactTestClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 31, 1, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestInitialize]
    public async Task Start()
    {
        Directory.CreateDirectory(home);
        factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(home, "test.db")};Pooling=False").Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceArtifactSchemaBootstrapper.EnsureCreatedAsync(db);
        var ws = new WorkspaceEntity { WorkspaceId = "ws", Team = new TeamEntity { TeamId = "team" } };
        foreach (var (id, level) in new[] { ("dev", WorkspaceAccessPolicy.Write), ("viewer", WorkspaceAccessPolicy.ReadOnly),
                     ("boss", WorkspaceAccessPolicy.Manage) })
            db.WorkspaceMembers.Add(new() { Workspace = ws, AccessLevel = level,
                User = new AppUserEntity { UserId = id, Username = id, Email = id + "@test.invalid" } });
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "task", DisplayKey = "#42", Title = "修复安装",
            Status = WorkspaceTaskStatus.Completed });
        await db.SaveChangesAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => factory.CreateDbContext());
        builder.Services.AddSingleton(PuddingDataPaths.FromRoot(home));
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<ArtifactStorage>();
        builder.Services.AddScoped<ArtifactCatalog>();
        builder.Services.AddScoped<ITaskArtifactPublisher, TaskArtifactPublisher>();
        builder.Services.Configure<WorkspaceTaskFeatureOptions>(x => x.Enabled = true);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(o => o.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000))
            .AddApplicationPart(typeof(WorkspaceArtifactsController).Assembly);
        app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/api/public"))
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, ctx.Request.Headers["actor"].FirstOrDefault() ?? "dev")], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    [TestCleanup]
    public async Task Stop()
    {
        client?.Dispose();
        if (app != null) await app.DisposeAsync();
        if (!Directory.Exists(home)) return;
        // Git creates read-only loose objects on Windows.
        foreach (var file in Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(home, true);
    }

    private void Actor(string actor)
    {
        client.DefaultRequestHeaders.Remove("actor");
        client.DefaultRequestHeaders.Add("actor", actor);
    }

    private async Task<HttpResponseMessage> Upload(string channel = "build", string name = "安装.apk",
        string task = "task", string? releaseId = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", name);
        form.Add(new StringContent("abcdef123"), "commitSha");
        form.Add(new StringContent(channel), "channel");
        form.Add(new StringContent(task), "taskId");
        if (releaseId != null) form.Add(new StringContent(releaseId), "releaseId");
        return await client.PostAsync(Files, form);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private async Task<string> Add() => (await Json(await Upload())).GetProperty("artifactId").GetString()!;

    [TestMethod]
    public async Task StreamedFile_HashRangeAttachmentQrAndDelete()
    {
        var file = await Json(await Upload());
        Assert.IsFalse(file.TryGetProperty("storageRelPath", out _));
        var id = file.GetProperty("artifactId").GetString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.AreEqual(hash, file.GetProperty("sha256").GetString());
        Assert.AreEqual(bytes.Length, file.GetProperty("sizeBytes").GetInt32());
        var path = Path.Combine(home, "artifacts", "ws", "202612", id!, "安装.apk");
        Assert.IsTrue(File.Exists(path));
        var route = $"{Files}/{id}";
        var download = await client.GetAsync(route + "/download");
        Assert.AreEqual("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        CollectionAssert.AreEqual(bytes, await download.Content.ReadAsByteArrayAsync());
        using var part = new HttpRequestMessage(HttpMethod.Get, route + "/download");
        part.Headers.Range = new(110007, 140123);
        var chunk = await client.SendAsync(part);
        Assert.AreEqual(HttpStatusCode.PartialContent, chunk.StatusCode);
        CollectionAssert.AreEqual(bytes[110007..140124], await chunk.Content.ReadAsByteArrayAsync());
        using var beyond = new HttpRequestMessage(HttpMethod.Get, route + "/download");
        beyond.Headers.Range = new(bytes.Length, null);
        Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, (await client.SendAsync(beyond)).StatusCode);
        var qr = await client.GetByteArrayAsync(route + "/qr");
        CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71 }, qr[..4]);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync(route)).StatusCode);
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
    }

    [TestMethod]
    public async Task RolesAndWorkspaceScope_NoChannelEscalationOrLeftoverFiles()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Upload("release")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Upload(name: "../bad.apk")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Upload(task: "foreign")).StatusCode);
        Assert.IsEmpty(Directory.GetFiles(home, "*.apk", SearchOption.AllDirectories));
        var id = await Add();
        var route = $"{Files}/{id}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route + "/share-links", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(route.Replace("/ws/", "/other/"))).StatusCode);
        Actor("viewer");
        Assert.AreEqual(0, (await Json(await client.GetAsync(Files))).GetProperty("total").GetInt32());
        foreach (var suffix in new[] { "", "/download", "/qr" })
            Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(route + suffix)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Upload()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.DeleteAsync(route)).StatusCode);
    }

    [TestMethod]
    public async Task Release_DraftAttachmentPublishNotesVisibilityAndIssuePrefill()
    {
        var input = new { tag = "v1", title = "版本一", publish = false };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Releases, input)).StatusCode);
        Actor("boss");
        var draft = await Json(await client.PostAsJsonAsync(Releases, input));
        var rid = draft.GetProperty("releaseId").GetString();
        var route = Releases + "/" + rid;
        Actor("dev");
        var id = (await Json(await Upload(releaseId: rid))).GetProperty("artifactId").GetString();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync(route + "/publish", null)).StatusCode);
        Actor("viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        Actor("boss");
        var release = await Json(await client.PostAsync(route + "/publish", null));
        Assert.AreEqual("- #42 修复安装", release.GetProperty("notesMarkdown").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsync(route + "/publish", null)).StatusCode);
        Actor("dev");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.DeleteAsync(Files + "/" + id)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Upload(releaseId: rid)).StatusCode);
        var prefill = await Json(await client.GetAsync(route + "/issue-prefill?artifactId=" + id));
        Assert.AreEqual(rid, prefill.GetProperty("foundInReleaseId").GetString());
        Assert.AreEqual(id, prefill.GetProperty("foundInArtifactId").GetString());
        Assert.AreEqual("abcdef123", prefill.GetProperty("commitSha").GetString());
        Assert.AreEqual(Root + "issues", prefill.GetProperty("issueUrl").GetString());
        Actor("viewer");
        Assert.AreEqual(1, (await Json(await client.GetAsync(route))).GetProperty("apks").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(Files + "/" + id + "/download")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(route + "/issue-prefill")).StatusCode);
        var list = await Json(await client.GetAsync(Files + "?channel=release&taskId=task&platform=android&releaseId=" + rid));
        Assert.AreEqual(1, list.GetProperty("total").GetInt32());
    }

    [TestMethod]
    public async Task Prerelease_DeveloperPublishesOnlySelectedFiles_QaCanDownload()
    {
        var id = await Add();
        await Add();
        var release = await Json(await client.PostAsJsonAsync(Releases,
            new { tag = "rc", title = "测试", isPrerelease = true, artifactIds = new[] { id } }));
        var rid = release.GetProperty("releaseId").GetString();
        Actor("viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(Releases + "/" + rid)).StatusCode);
        Assert.AreEqual(0, (await Json(await client.GetAsync(Releases))).GetProperty("total").GetInt32());
        await using var scope = app.Services.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<ArtifactCatalog>();
        var qa = ArtifactAccess.ForRole("ws", "tester", "qa");
        var result = await catalog.ListAsync(qa, new(), default);
        Assert.AreEqual(1, result.Total);
        Assert.AreEqual("prerelease", result.Items.Single().Channel);
        Assert.IsFalse(qa.Upload);
        Assert.IsFalse(ArtifactAccess.ForRole("ws", "reporter", "reporter").CanDownload("prerelease"));
        await Assert.ThrowsAsync<ArtifactException>(() => catalog.GetAsync(
            ArtifactAccess.ForRole("another", "dev", "developer"), id, default));
    }

    [TestMethod]
    public async Task PublicLink_HashedTokenAtomicLimitRevocationAndExpiry()
    {
        var id = await Add();
        Actor("boss");
        var route = $"{Files}/{id}/share-links";
        async Task<JsonElement> Share() => await Json(await client.PostAsJsonAsync(route,
            new { maxDownloads = 1, expiresAtUtc = clock.Now.AddMinutes(5) }));
        var first = await Share();
        var url = first.GetProperty("url").GetString()!;
        var token = new Uri(url).Query[3..];
        Assert.IsFalse(first.TryGetProperty("tokenHash", out _));
        await using var db = factory.CreateDbContext();
        var link = await db.Set<ArtifactShareLink>().AsNoTracking().SingleAsync();
        Assert.AreNotEqual(token, link.TokenHash);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(url.Replace(token, new string('X', 43)))).StatusCode);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.GetAsync(url)));
        CollectionAssert.AreEqual(bytes, await attempts.Single(x => x.IsSuccessStatusCode).Content.ReadAsByteArrayAsync());
        Assert.AreEqual(3, attempts.Count(x => x.StatusCode == HttpStatusCode.NotFound));
        var second = await Share();
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync(route + "/" + second.GetProperty("shareId"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(second.GetProperty("url").GetString())).StatusCode);
        var third = await Share();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(third.GetProperty("url").GetString())).StatusCode);
    }

    [TestMethod]
    public async Task PublishTool_LiveTaskHeadDraftAndPathBoundary()
    {
        await using var db = factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync();
        task.ActiveAssignmentId = "a1";
        task.Status = WorkspaceTaskStatus.InProgress;
        var assignment = new TaskAssignmentAttemptEntity { AttemptId = "a1", AgentId = "worker", WorkspaceId = "ws",
            TaskId = task.TaskId, Status = AssignmentAttemptStatus.InProgress };
        db.TaskAssignmentAttempts.Add(assignment);
        await db.SaveChangesAsync();

        var draft = await Json(await client.PostAsJsonAsync(Releases,
            new { tag = "rc1", title = "试用版", isPrerelease = true, publish = false }));
        var release = draft.GetProperty("releaseId").GetString();
        var cwd = Directory.CreateDirectory(Path.Combine(home, "checkout")).FullName;
        using var output = new MemoryStream();
        Assert.AreEqual(0, await GateProcess.ExecuteAsync("git", cwd, Stream.Null, default, "init", "-q"));
        Assert.AreEqual(0, await GateProcess.ExecuteAsync("git", cwd, Stream.Null, default, "-c", "user.name=fixture",
            "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-qm", "test"));
        Assert.AreEqual(0, await GateProcess.ExecuteAsync("git", cwd, output, default, "rev-parse", "HEAD"));
        var head = System.Text.Encoding.ASCII.GetString(output.ToArray()).Trim();
        await File.WriteAllBytesAsync(Path.Combine(cwd, "app.apk"), bytes);

        var tool = ActivatorUtilities.CreateInstance<PublishArtifactTool>(app.Services);
        var registry = new PuddingToolRegistry([tool]);
        Assert.AreEqual("publish_artifact", registry.ListDescriptors().Single().ToolId);
        CollectionAssert.AreEqual(new[] { "path" }, tool.Descriptor.Parameters.Required.ToArray());
        var context = new ToolExecutionContext
        {
            WorkspaceId = "ws", AgentInstanceId = "worker", SessionId = "session", WorkingDirectory = cwd,
            ActiveTask = new() { WorkspaceId = "ws", TaskId = task.TaskId, AssignmentId = "a1", AgentId = "worker",
                Origin = "task.manual", Priority = "p1", ExecutionWindow = "anytime" }
        };
        Task<ToolExecutionResult> Call(string path, ToolExecutionContext ctx) => tool.ExecuteAsync(new()
        {
            ToolCallId = "test", ArgumentsJson = JsonSerializer.Serialize(new { path, release_id = release }),
            Context = ctx
        });
        Assert.IsFalse((await Call("app.apk", context with { ActiveTask = null })).Success);
        Assert.IsFalse((await Call("app.apk", context with { AgentInstanceId = "other" })).Success);
        Assert.IsFalse((await Call("../test.db", context)).Success);
        Assert.IsFalse((await Call(".git/HEAD", context)).Success);
        var result = await Call("app.apk", context);
        Assert.IsTrue(result.Success, result.Error);
        var file = await db.Set<ArtifactFile>().SingleAsync();
        Assert.AreEqual(task.TaskId, file.TaskId);
        Assert.AreEqual(head, file.CommitSha);
        Assert.AreEqual(release, file.ReleaseId);
        Assert.AreEqual("build", file.Channel);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Sha256);
        assignment.ReleasedAtUtc = clock.Now;
        await db.SaveChangesAsync();
        Assert.IsFalse((await Call("app.apk", context)).Success);
        Assert.AreEqual(1, await db.Set<ArtifactFile>().CountAsync());
    }

    [TestMethod]
    public async Task Bootstrap_PreservesMultiplePluginVersionsAndCanRepeat()
    {
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE workspace_artifacts(artifact_version_id TEXT PRIMARY KEY, workspace_id TEXT,
                artifact_id TEXT, version TEXT, content_ref TEXT, payload_hash TEXT, created_at TEXT);
            INSERT INTO workspace_artifacts VALUES('1','ws','plugin','v1','one','a','2026-12-30'),
                                                  ('2','ws','plugin','v2','two','b','2026-12-31');
            """);
        await WorkspaceArtifactSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceArtifactSchemaBootstrapper.EnsureCreatedAsync(db);
        Assert.AreEqual(2, await db.WorkspaceArtifacts.CountAsync(x => x.ArtifactId == "plugin"));
        Assert.AreEqual(0, await db.Set<ArtifactFile>().CountAsync());
        Assert.AreEqual(0, await db.Set<ArtifactRelease>().CountAsync());
        Assert.AreEqual(0, await db.Set<ArtifactShareLink>().CountAsync());
    }
}
