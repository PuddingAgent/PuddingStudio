using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;
using SkiaSharp;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass]
public sealed class ManageTasksImageTests : ManageTasksToolTestBase
{
    protected override string WorkspaceId => "ws-1";

    [TestMethod]
    public async Task RoundTripAcrossBothFieldsAndLongDiscussion()
    {
        using var area = new ImageArea();
        var tool = CreateTool(area.Root);
        var context = Context() with
        {
            WorkingDirectory = area.Root,
            CallerLlmSnapshot = new("test", "vision", "responses", ["vision"])
        };
        Task<ToolExecutionResult> Run(object args, bool text = false) => tool.ExecuteAsync(new()
        {
            Context = text ? context with { CallerLlmSnapshot = new("test", "text", "responses", []) } : context,
            ToolCallId = Guid.NewGuid().ToString("N"), ArgumentsJson = JsonSerializer.Serialize(args)
        });
        static JsonElement Output(ToolExecutionResult result)
        {
            Assert.IsTrue(result.Success, result.Error);
            return JsonSerializer.Deserialize<JsonElement>(result.Output!);
        }

        var create = Output(await Run(new
        {
            action = "create", title = "images", description = "body {{image:2}} end",
            acceptance_criteria = "verify {{image:1}} here", images = new[] { "0.png", "1.png" }
        })).GetProperty("task");
        var id = create.GetProperty("task_id").GetString();
        var body = create.GetProperty("description").GetString();
        StringAssert.Contains(body, "body ![图 2](/api/workspaces/ws-1/vision-artifacts/");
        StringAssert.Contains(create.GetProperty("acceptance_criteria").GetString(), "verify ![图 1]");
        var patch = Output(await Run(new
        {
            action = "update", task_id = id, expected_version = create.GetProperty("version").GetInt32(),
            acceptance_criteria = "revised", images = new[] { "2.png" }
        })).GetProperty("task");
        Assert.AreEqual(body, patch.GetProperty("description").GetString());
        StringAssert.Contains(patch.GetProperty("acceptance_criteria").GetString(), "revised\n\n![图 1]");
        var append = Output(await Run(new { action = "update", task_id = id, images = new[] { "3.png" } })).GetProperty("task");
        StringAssert.StartsWith(append.GetProperty("description").GetString(), body + "\n\n![图 1]");
        var posts = new List<string>();
        for (int i = 4; i <= 9; i++)
        {
            var post = Output(await Run(new { action = "comment", task_id = id, content = $"post {i}", images = new[] { $"{i}.png" } }));
            posts.Add(post.GetProperty("comment_id").GetString()!);
        }
        var get = await Run(new { action = "get", task_id = id });
        var result = Output(get);
        Assert.HasCount(4, get.ToolContentParts!);
        var attached = result.GetProperty("attachedImages");
        Assert.IsTrue(attached.EnumerateArray().Take(3).All(i => i.GetProperty("commentId").ValueKind == JsonValueKind.Null));
        Assert.AreEqual(posts.Last(), attached[3].GetProperty("commentId").GetString());
        var omitted = result.GetProperty("omittedImages");
        Assert.AreEqual(5, omitted.GetArrayLength());
        var oldest = omitted[4];
        Assert.AreEqual(posts.First(), oldest.GetProperty("commentId").GetString());
        Assert.AreEqual("image/png", oldest.GetProperty("mimeType").GetString());
        Assert.IsGreaterThan(0L, oldest.GetProperty("sizeBytes").GetInt64());
        var artifact = oldest.GetProperty("artifactId").GetString()!;
        var read = new { action = "read_image", task_id = id, artifact_id = artifact };
        var single = await Run(read);
        Output(single);
        Assert.HasCount(1, single.ToolContentParts!);
        var text = await Run(read, text: true);
        var notice = Output(text).GetProperty("imageNotice").GetString();
        StringAssert.Contains(notice, "含 1 张图");
        StringAssert.Contains(notice, artifact);
        Assert.IsNull(text.ToolContentParts);
        var other = Output(await Run(new { action = "create", title = "empty" })).GetProperty("task").GetProperty("task_id").GetString();
        Assert.IsFalse((await Run(new { action = "read_image", task_id = other, artifact_id = artifact })).Success);
        Assert.IsFalse((await Run(new { action = "read_image", task_id = id })).Success);
    }

    [TestMethod]
    public async Task ImagePolicyRejectsInvalidWritesBeforeMutatingTask()
    {
        using var area = new ImageArea();
        var tool = CreateTool(area.Root);
        Task<ToolExecutionResult> Run(object args) => tool.ExecuteAsync(new()
        {
            Context = Context() with { WorkingDirectory = area.Root }, ToolCallId = Guid.NewGuid().ToString("N"),
            ArgumentsJson = JsonSerializer.Serialize(args)
        });
        File.WriteAllText(Path.Combine(area.Root, "fake.png"), "not an image");
        foreach (var images in new[] { new[] { "../0.png" }, ["fake.png"], Enumerable.Repeat("0.png", 5).ToArray() })
        {
            var rejected = await Run(new { action = "create", title = "bad", images });
            Assert.IsFalse(rejected.Success);
            StringAssert.Contains(rejected.Error, "PNG");
        }
        await using var db = Factory.CreateDbContext();
        Assert.AreEqual(0, db.WorkspaceTasks.Count());
        var created = await Run(new { action = "create", title = "ok" });
        var id = JsonSerializer.Deserialize<JsonElement>(created.Output!).GetProperty("task").GetProperty("task_id").GetString();
        Assert.IsFalse((await Run(new { action = "update", task_id = id, title = "bad", images = new[] { "../0.png" } })).Success);
        Assert.AreEqual("ok", db.WorkspaceTasks.Single().Title);
    }

    private ManageTasksTool CreateTool(string root) => new(new WorkspaceTaskAdminService(Factory),
        Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }), NullLogger<ManageTasksTool>.Instance,
        new PuddingRuntimeTests.Tools.TestTaskGrant(), new TaskDiscussionService(Factory),
        images: new TaskImages(new VisionArtifactStorageService(PuddingDataPaths.FromRoot(root),
            NullLogger<VisionArtifactStorageService>.Instance), Factory));

    private sealed class ImageArea : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("board-images-").FullName;
        public ImageArea()
        {
            using var bitmap = new SKBitmap(16, 16);
            for (byte i = 0; i < 10; i++)
            {
                bitmap.Erase(new SKColor(i, 150, 180));
                using var image = SKImage.FromBitmap(bitmap);
                using var png = image.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(Path.Combine(Root, $"{i}.png"), png.ToArray());
            }
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
