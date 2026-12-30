using Microsoft.Extensions.Logging.Abstractions;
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
        var ids = await Images.ResolveAsync("alpha", [text, text], default);
        Assert.Equal(2, ids.Count);
        var files = await PuddingHost.Services.StudioCliImageBridge.ResolveAsync("alpha", ids, Storage, default);
        using var actual = SKBitmap.Decode(files[0].LocalPath);
        Assert.Equal(12, actual.GetPixel(4, 4).Red);
        Assert.Empty(await Images.ResolveAsync("beta", [text, text.Replace("alpha", "beta")], default));
        Assert.Empty(await Images.ResolveAsync("alpha", [text.Replace("](/api", "](https://example.org/api")], default));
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
    public async Task DeduplicateAndCapPerPage()
    {
        var fields = new List<string>();
        for (byte i = 0; i < 6; i++)
        {
            Save("test.png", red: i);
            fields.Add(await Images.EmbedAsync("alpha", root, "截图", ["test.png"], default));
        }
        Assert.Equal(4, (await Images.ResolveAsync("alpha", fields, default)).Count);
    }
}
