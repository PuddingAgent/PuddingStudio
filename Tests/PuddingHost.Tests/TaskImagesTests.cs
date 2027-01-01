using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingRuntime.Services.TaskTools;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using SkiaSharp;

namespace PuddingHost.Tests;

public sealed class TaskImagesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("task-images-").FullName;
    private VisionArtifactStorageService Storage => new(PuddingDataPaths.FromRoot(root),
        NullLogger<VisionArtifactStorageService>.Instance);
    private TaskImages Images => new(Storage, null!);

    public void Dispose() => Directory.Delete(root, true);

    private void Save(string file, int width = 20, SKEncodedImageFormat format = SKEncodedImageFormat.Png, byte red = 220)
    {
        using var bitmap = new SKBitmap(width, 10);
        bitmap.Erase(new SKColor(red, 35, 13));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, 90);
        File.WriteAllBytes(Path.Combine(root, file), encoded.ToArray());
    }

    private static TaskPostPage Page(params string[] fields) => new(fields.Select((text, i) =>
        new TaskPost(i, $"post-{i}", "agent", "test", text, DateTimeOffset.UtcNow, null, null, false, null, 0)).ToArray(), null);

    private async Task<string[]> ResolveAsync(string workspace, params string[] fields) =>
        (await Images.ReadAsync(workspace, null, Page(fields), default)).Attached.Select(f => f.FrameId).ToArray();

    [Fact]
    public async Task InlineOrderRetryIsolationAndRealPixels()
    {
        Save("original.png");
        Save("after.png", red: 12);
        Task<string> Post() => Images.EmbedAsync("alpha", root, "修改后 {{image:2}} 修改前", ["original.png", "after.png"], default);
        var text = await Post();
        Assert.Equal(text, await Post());
        Assert.DoesNotContain(root, text);
        Assert.Contains("修改后 ![图 2](/api/workspaces/alpha/vision-artifacts/vision-", text);
        Assert.Contains("修改前\n\n![图 1]", text);
        var ids = await ResolveAsync("alpha", text, text);
        Assert.Equal(2, ids.Length);
        var files = await PuddingHost.Services.StudioCliImageBridge.ResolveAsync("alpha", ids, Storage, default);
        using var actual = SKBitmap.Decode(files[0].LocalPath);
        Assert.Equal(12, actual.GetPixel(4, 4).Red);
        Assert.Empty(await ResolveAsync("beta", text, text.Replace("alpha", "beta")));
        Assert.Empty(await ResolveAsync("alpha", text.Replace("](/api", "](https://example.org/api")));
    }

    [Fact]
    public async Task RejectFakeOversizeAndUntrustedPaths()
    {
        File.WriteAllText(Path.Combine(root, "fake.png"), "<svg/>");
        Save("wide.png", 8193);
        Save("test.png");
        foreach (var name in new[] { "fake.png", "wide.png", "../test.png", Path.Combine(root, "test.png"), ".git/test.png" })
            await Assert.ThrowsAsync<TaskStoreException>(() => Images.EmbedAsync("alpha", root, "截图", [name], default));
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            Images.EmbedAsync("alpha", root, "截图", Enumerable.Repeat("test.png", 5).ToArray(), default));
    }

    [Fact]
    public void ProjectionKeepsOriginalIdsAndOmitsInternalPreviewReferences()
    {
        var original = new TaskImageInfo("original", null, "image/png", 1024);
        var old = new TaskImageInfo("older", "post", "image/jpeg", 123);
        var result = TaskImageProjection.Attach(JsonSerializer.SerializeToElement(new { task_id = "abc" }),
            new([new(original, "internal-preview")], [old], "read_image"));
        Assert.Equal("abc", result.GetProperty("task_id").GetString());
        Assert.Equal("original", result.GetProperty("attachedImages")[0].GetProperty("artifactId").GetString());
        Assert.Equal("post", result.GetProperty("omittedImages")[0].GetProperty("commentId").GetString());
        Assert.DoesNotContain("internal-preview", result.GetRawText());
    }

    [Fact]
    public async Task ByteBudgetSkipsLargeHistoryAndAllowsAnIndependentRead()
    {
        var fields = new List<string>();
        for (byte i = 0; i < 3; i++)
        {
            Save("large.png", red: i);
            using (var file = File.OpenWrite(Path.Combine(root, "large.png"))) file.SetLength(7 * 1024 * 1024);
            fields.Add(await Images.EmbedAsync("alpha", root, "shot", ["large.png"], default));
        }
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            Images.EmbedAsync("alpha", root, "large", ["large.png", "large.png", "large.png"], default));
        var page = Page([.. fields]);
        var batch = await Images.ReadAsync("alpha", null, page, default);
        Assert.Equal(2, batch.Attached.Count);
        var old = Assert.Single(batch.Omitted);
        Assert.Equal(7 * 1024 * 1024, old.SizeBytes);
        Assert.Equal("post-0", old.CommentId);
        Assert.Equal(old.ArtifactId, Assert.Single((await Images.ReadAsync("alpha", null, page, default,
            artifactId: old.ArtifactId)).Attached).FrameId);
    }

    [Fact]
    public async Task DeduplicateAndCapPerPage()
    {
        var fields = new List<string>();
        for (byte i = 0; i < 6; i++)
        {
            Save("test.png", red: i);
            fields.Add(await Images.EmbedAsync("alpha", root, "截图", ["test.png"], default));
        }
        var page = Page([.. fields]);
        var batch = await Images.ReadAsync("alpha", null, page, default);
        Assert.Equal(["post-5", "post-4", "post-3", "post-2"], batch.Attached.Select(f => f.Source.CommentId));
        Assert.Equal(["post-1", "post-0"], batch.Omitted.Select(i => i.CommentId));
        var oldest = batch.Omitted.Last();
        Assert.Equal("image/png", oldest.MimeType);
        Assert.True(oldest.SizeBytes > 0);
        var one = await Images.ReadAsync("alpha", null, page, default, artifactId: oldest.ArtifactId);
        Assert.Equal(oldest, Assert.Single(one.Attached).Source);
        Assert.Empty(one.Omitted);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            Images.ReadAsync("beta", null, page, default, artifactId: oldest.ArtifactId));
    }
}
