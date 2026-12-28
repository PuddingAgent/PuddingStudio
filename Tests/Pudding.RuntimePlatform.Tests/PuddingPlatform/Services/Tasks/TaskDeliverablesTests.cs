using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingDeliverables;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed class TaskDeliverablesTests
{
    private const string Ws = "ws";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pudding-archive-" + Guid.NewGuid().ToString("N"));
    private string Project => Path.Combine(_root, "project");
    private string _id = null!;
    private PlatformDbContextFactory _factory = null!;
    private HttpClient _client = null!;
    private WebApplication _app = null!;
    private string Route => $"api/workspaces/{Ws}/tasks/{_id}/deliverables/";

    [TestInitialize]
    public async Task Setup()
    {
        Directory.CreateDirectory(Project);
        var paths = PuddingDataPaths.FromRoot(Path.Combine(_root, "data"));
        Directory.CreateDirectory(paths.WorkspaceRoot(Ws));
        _factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Pooling=False").Options);
        await using var db = _factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var ws = new WorkspaceEntity { WorkspaceId = Ws, Team = new TeamEntity { TeamId = "team" }, ProjectBasePath = Project };
        db.WorkspaceMembers.Add(new() { Workspace = ws, AccessLevel = WorkspaceAccessPolicy.ReadOnly,
            User = new AppUserEntity { UserId = "reader", Username = "reader", Email = "reader@test.invalid" } });
        db.AppUsers.Add(new() { UserId = "owner", Username = "owner", Email = "owner@test.invalid", UserType = UserType.Admin });
        await db.SaveChangesAsync();
        _id = (await new SqliteWorkspaceTaskStore(_factory).CreateTaskAsync(
            new CreateTaskRequest { WorkspaceId = Ws, Title = "交付清单" })).TaskId;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IDbContextFactory<PlatformDbContext>>(_factory);
        builder.Services.AddScoped(_ => _factory.CreateDbContext());
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(new WorkspacePathValidator(paths));
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(options => options.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000))
            .AddApplicationPart(typeof(TaskDeliverablesController).Assembly);
        _app = builder.Build();
        _app.UseRouting();
        _app.Use(async (ctx, next) =>
        {
            var actor = ctx.Request.Headers["fixture-user"].FirstOrDefault() ?? "reader";
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor)], "fixture");
            if (actor == "owner") identity.AddClaim(new Claim(ClaimTypes.Role, "admin"));
            ctx.User = new ClaimsPrincipal(identity);
            await next();
        });
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _client?.Dispose();
        if (_app != null) await _app.DisposeAsync();
        var link = Path.Combine(Project, ".work", "交付", "escape");
        if (new DirectoryInfo(link).LinkTarget != null) Directory.Delete(link);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private Task<TaskPost> Post(string content, bool formal = true, string? name = null, byte[]? data = null) =>
        new TaskDiscussionService(_factory).WriteAsync(Ws, _id, TaskCommentAuthorKind.User, "owner",
            new(content, Deliverable: formal, FileName: name, File: data), default);

    private async Task<JsonElement[]> Items(string scope = "latest")
    {
        var json = await _client.GetFromJsonAsync<JsonElement>(Route + "manifest?scope=" + scope);
        Assert.AreEqual(scope, json.GetProperty("scope").GetString());
        Assert.AreEqual(_id, json.GetProperty("taskId").GetString());
        var items = json.GetProperty("items").EnumerateArray().ToArray();
        Assert.AreEqual(items.Length, json.GetProperty("summary").GetProperty("totalCount").GetInt32());
        return items;
    }

    private static string? Field(JsonElement item, string field) => item.TryGetProperty(field, out var value)
        ? value.GetString() : null;
    private Task<HttpResponseMessage> Archive(object body) => _client.PostAsJsonAsync(Route + "archive", body);

    [TestMethod]
    public async Task ReadOnlyMember_StreamsChineseFilesAttachmentAndSummary_SkipsMissingAndLinks()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Project, ".work", "交付")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "说明.txt"), "完整中文");
        await File.WriteAllTextAsync(Path.Combine(Project, "报告.md"), "# 结论");
        var git = Directory.CreateDirectory(Path.Combine(dir, ".git")).FullName;
        await File.WriteAllTextAsync(Path.Combine(git, "hidden.txt"), "must not export");
        var outside = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "must not export");
        var link = Path.Combine(dir, "escape");
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
                { UseShellExecute = false, CreateNoWindow = true })!;
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, outside);
        var post = await Post("已交付\n报告.md\n.work/交付/\n丢失.txt\n.work/交付/escape/secret.txt\nhttps://example.invalid/report",
            name: "原件.zip", data: [0, 1, 255]);

        var items = await Items();
        Assert.IsTrue(items.Single(i => Field(i, "label") == "报告.md").GetProperty("previewable").GetBoolean());
        Assert.AreEqual(1, items.Single(i => Field(i, "kind") == "directory").GetProperty("childCount").GetInt32());
        Assert.AreEqual("unavailable", Field(items.Single(i => Field(i, "label") == "路径不可用"), "status"));
        var missing = items.Single(i => Field(i, "status") == "missing");
        foreach (var field in new[] { "exists", "downloadable", "previewable" })
            Assert.IsFalse(missing.GetProperty(field).GetBoolean());
        Assert.AreEqual("https://example.invalid/report", Field(items.Single(i => Field(i, "kind") == "external"), "url"));

        using var response = await Archive(new { includeTextSummary = true });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("deliverables.zip", response.Content.Headers.ContentDisposition!.FileNameStar!);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore && response.Headers.CacheControl.Private);
        Assert.AreEqual("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.HasCount(4, zip.Entries);
        string Read(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }
        Assert.AreEqual("完整中文", Read("files/.work/交付/说明.txt"));
        Assert.AreEqual("# 结论", Read("files/报告.md"));
        Assert.Contains("已交付", Read("deliverables-summary.md"));
        using var attachment = zip.GetEntry($"attachments/{post.CommentId[..8]}_原件.zip")!.Open();
        var bytes = new byte[3];
        await attachment.ReadExactlyAsync(bytes);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 255 }, bytes);
    }

    [TestMethod]
    public async Task Latest_FallsBackToDiscussion_AllDeduplicatesReferences_ArchiveRebuildsScope()
    {
        await File.WriteAllTextAsync(Path.Combine(Project, "old.md"), "old");
        var first = await Post("old.md", false, "讨论.txt", [1]);
        Assert.HasCount(2, await Items());
        var older = await Post("old.md\nsame.csv");
        var last = await Post("same.csv");
        await Post("old.md", false, "补充.txt", [2]);
        var latest = await Items();
        Assert.HasCount(3, latest);
        Assert.IsFalse(latest.Any(i => Field(i, "label") == "old.md"));
        var history = await Items("all");
        var same = history.Single(i => Field(i, "label") == "same.csv");
        Assert.AreEqual(last.CommentId, Field(same, "commentId"));
        CollectionAssert.AreEqual(new[] { last.CommentId, older.CommentId },
            same.GetProperty("mentionedInCommentIds").Deserialize<string[]>());
        Assert.IsFalse(history.Single(i => Field(i, "id") == "att:" + first.CommentId)
            .GetProperty("isFormalDeliverable").GetBoolean());
        var ids = new[] { Field(history.Single(i => Field(i, "label") == "old.md"), "id") };
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { itemIds = ids })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Archive(new { scope = "all", itemIds = ids })).StatusCode);
        File.Delete(Path.Combine(Project, "old.md"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { scope = "all", itemIds = ids })).StatusCode);
    }

    [TestMethod]
    public async Task Manifest_ProjectsCurrentReceipt_OnlyAdminSeesSignedFiles_NeverDiff()
    {
        await File.WriteAllTextAsync(Path.Combine(Project, "report.md"), "proof");
        await VerifiedTaskFixture.CompleteAsync(_factory, _id);
        var item = (await Items()).Single();
        Assert.AreEqual("verification_evidence", Field(item, "source"));
        Assert.AreEqual("report.md", Field(item, "path"));
        var snapshot = await new TaskDeliveryReader(_factory, new(_factory, new()))
            .ReadAsync(Ws, _id, "owner", true, true, default);
        var restricted = snapshot with
        {
            Signature = new("review", DateTimeOffset.UtcNow, "commit", 1, 1, 0, [], ["internal.cs"], "diff.txt"),
            Checks = [new("a", "check", true, "ok", "reports", ["file:report.md", "https://example.invalid/", "gate://id/diff"])]
        };
        var publicRefs = TaskDeliverableManifestService.Evidence(restricted, false).Select(i => i.Path).ToArray();
        CollectionAssert.AreEqual(new[] { "report.md", "https://example.invalid/" }, publicRefs);
        var adminRefs = TaskDeliverableManifestService.Evidence(restricted, true).Select(i => i.Path).ToArray();
        CollectionAssert.AreEqual(new[] { "report.md", "https://example.invalid/", "internal.cs" }, adminRefs);
    }

    [TestMethod]
    public async Task RejectsEscapesRawPathsInvalidIdsAndNonMembers_WithoutLeakingHost()
    {
        var secret = Path.Combine(_root, "private.txt");
        await File.WriteAllTextAsync(secret, "outside");
        await Post($"[{nameof(secret)}]({secret})\n../outside.txt\n.git/config.txt\nhttps://example.invalid/\nmissing.md");
        var items = await Items();
        Assert.DoesNotContain(_root.Replace('\\', '/'), JsonSerializer.Serialize(items).Replace("\\\\", "/"));
        Assert.HasCount(3, items.Where(i => Field(i, "status") == "unavailable").ToList());
        foreach (var row in items.Where(i => Field(i, "status") == "unavailable"))
        {
            Assert.IsNull(Field(row, "path"));
            Assert.IsFalse(row.GetProperty("exists").GetBoolean());
        }
        var denied = items.Where(i => Field(i, "kind") != "text").Select(i => Field(i, "id")).ToArray();
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { itemIds = denied })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { itemIds = new[] { secret } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Archive(new { path = secret })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Archive(new { scope = "unknown" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(Route + "manifest?scope=unknown")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(Route.Replace(_id, "other") + "manifest")).StatusCode);
        _client.DefaultRequestHeaders.Add("fixture-user", "outsider");
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(Route + "manifest")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { })).StatusCode);
        await using var db = _factory.CreateDbContext();
        (await db.Workspaces.SingleAsync(w => w.WorkspaceId == Ws)).IsEnabled = false;
        await db.SaveChangesAsync();
        _client.DefaultRequestHeaders.Remove("fixture-user");
        _client.DefaultRequestHeaders.Add("fixture-user", "owner");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { })).StatusCode);
    }

    [TestMethod]
    public async Task Archive_RejectsAnotherCardsIdsAndUnsafeAttachmentNames()
    {
        var first = await Post("第一份", name: "first.txt", data: [1]);
        var firstRoute = Route;
        _id = (await new SqliteWorkspaceTaskStore(_factory).CreateTaskAsync(
            new CreateTaskRequest { WorkspaceId = Ws, Title = "另一张卡" })).TaskId;
        var second = await Post("第二份", name: "second.txt", data: [2]);
        var foreign = new { itemIds = new[] { "att:" + first.CommentId }, includeTextSummary = true };
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(foreign)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsJsonAsync(firstRoute + "archive", foreign)).StatusCode);

        // Corrupted persisted metadata must still be rejected independently of upload validation.
        await using var db = _factory.CreateDbContext();
        var detail = await db.TaskPostDetails.SingleAsync(d => d.CommentId == second.CommentId);
        detail.FileName = "../../outside.txt";
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, (await Archive(new { })).StatusCode);

        // This admin can read both workspaces, but the URL must still match the task's owner.
        _client.DefaultRequestHeaders.Add("fixture-user", "owner");
        var other = Route.Replace("/ws/", "/default/");
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(other + "manifest")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(other + "archive", foreign)).StatusCode);
    }

    [TestMethod]
    public async Task Archive_RechecksFileAtWriteTime_AndDeduplicatesDirectorySelections()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Project, "folder")).FullName;
        var file = Path.Combine(folder, "data.txt");
        await File.WriteAllTextAsync(file, "before");
        await Post("folder/\nfolder/data.txt");
        var paths = PuddingDataPaths.FromRoot(Path.Combine(_root, "data"));
        var manifest = await new TaskDeliverableManifestService(_factory, paths, new(paths))
            .ReadAsync(Ws, _id, "reader", false, "latest", default);
        Assert.IsNotNull(manifest);
        await using var db = _factory.CreateDbContext();
        var plan = new TaskDeliverableArchiveService(db, manifest.Workspace);
        await plan.PlanAsync(manifest.Manifest, null, false, default);
        Assert.AreEqual(1, plan.Count);
        await File.AppendAllTextAsync(file, "after");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() => plan.WriteAsync(output, default));
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task Manifest_AbsolutePathsBecomeRelative_AndDirectoryCountsAreBounded()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Project, "folder")).FullName;
        for (var i = 0; i < 101; i++) File.Create(Path.Combine(folder, $"{i}.txt")).Dispose();
        var path = Path.Combine(folder, "0.txt");
        await Post($"完成报告 [报告]({path})\nfolder/\nhttps://example.invalid/log");
        var items = await Items();
        var file = items.Single(i => Field(i, "kind") == "file");
        Assert.AreEqual("folder/0.txt", Field(file, "path"));
        Assert.AreEqual("folder/0.txt", Field(file.GetProperty("downloadTarget"), "path"));
        var dir = items.Single(i => Field(i, "kind") == "directory");
        Assert.AreEqual(100, dir.GetProperty("childCount").GetInt32());
        Assert.IsTrue(dir.GetProperty("childCountTruncated").GetBoolean());
        var text = Field(items.Single(i => Field(i, "kind") == "text"), "content")!;
        Assert.Contains("完成报告", text);
        Assert.Contains("https://example.invalid/log", text);
        Assert.DoesNotContain(_root, text);
        Assert.DoesNotContain("fullPath", JsonSerializer.Serialize(items));
    }

    [TestMethod]
    public async Task Archive_DefaultSelectsOnlyDownloadable_ExplicitOversizeReturns413()
    {
        using (var stream = File.Create(Path.Combine(Project, "large.zip")))
            stream.SetLength(DeliverableLimits.MaxDownloadBytes + 1L);
        await File.WriteAllTextAsync(Path.Combine(Project, "small.md"), "ok");
        await Post("large.zip\nsmall.md");
        var large = (await Items()).Single(i => Field(i, "label") == "large.zip");
        Assert.IsTrue(large.GetProperty("exists").GetBoolean());
        Assert.IsFalse(large.GetProperty("downloadable").GetBoolean());
        using var response = await Archive(new { });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.AreEqual("files/small.md", zip.Entries.Single().FullName);
        using var tooLarge = await Archive(new { itemIds = new[] { Field(large, "id") } });
        Assert.AreEqual(413, (int)tooLarge.StatusCode);
    }

    [TestMethod]
    [DataRow("count")]
    [DataRow("depth")]
    [DataRow("bytes")]
    public async Task Archive_OverBudgetReturnsClean413BeforeZip(string limit)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Project, "out")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "first.txt"), "first");
        switch (limit)
        {
            case "bytes":
                using (var stream = File.Create(Path.Combine(dir, "large.bin")))
                    stream.SetLength(DeliverableLimits.MaxArchiveTotalBytes);
                break;
            case "depth":
                for (var i = 0; i <= DeliverableLimits.MaxArchiveDepth; i++)
                    dir = Directory.CreateDirectory(Path.Combine(dir, "x")).FullName;
                break;
            case "count":
                for (var i = 0; i < DeliverableLimits.MaxArchiveEntries; i++)
                    File.Create(Path.Combine(dir, $"{i}.bin")).Dispose();
                break;
        }
        await Post("out/");
        using var response = await Archive(new { });
        Assert.AreEqual(413, (int)response.StatusCode);
        Assert.IsNull(response.Content.Headers.ContentDisposition);
        Assert.AreEqual("documents.archive_limit_exceeded",
            Field(await response.Content.ReadFromJsonAsync<JsonElement>(), "errorCode"));
    }

    [TestMethod]
    public async Task Manifest_TruncatesProbes_ActorAndGlobalLimitsReturn429()
    {
        await Post(string.Join("\n", Enumerable.Range(0, 101).Select(i => $"{i}.txt")));
        var json = await _client.GetFromJsonAsync<JsonElement>(Route + "manifest");
        Assert.IsTrue(json.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(100, json.GetProperty("summary").GetProperty("missingCount").GetInt32());
        using (var reader = TaskDeliverableArchiveService.TryAcquire("reader"))
        {
            Assert.IsNotNull(reader);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, (await Archive(new { })).StatusCode);
        }
        using var one = TaskDeliverableArchiveService.TryAcquire("one");
        using var two = TaskDeliverableArchiveService.TryAcquire("two");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await Archive(new { })).StatusCode);
    }
}
