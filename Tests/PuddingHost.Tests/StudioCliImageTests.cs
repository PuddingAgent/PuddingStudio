using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgentRuntimeBridge;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingHost.Services;
using PuddingPlatform.Services;
using SkiaSharp;

namespace PuddingHost.Tests;

public sealed class StudioCliImageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("studio-cli-images-").FullName;
    private VisionArtifactStorageService Storage => new(PuddingDataPaths.FromRoot(root),
        NullLogger<VisionArtifactStorageService>.Instance);

    public void Dispose() => Directory.Delete(root, true);

    private async Task<VisualArtifactLocalFile> UploadAsync(int bytes = 0, string workspace = "alpha")
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Coral);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var data = encoded.ToArray();
        if (bytes > data.Length) Array.Resize(ref data, bytes);
        using var stream = new MemoryStream(data);
        var uploaded = await Storage.SaveAsync(workspace, stream, "image/png");
        return (await Storage.ResolveLocalFileAsync(workspace, uploaded.ArtifactId))!;
    }

    [Fact]
    public async Task CannotResolveArtifactsFromOtherWorkspacesOrClientPaths()
    {
        var source = await UploadAsync();
        foreach (var (workspace, id) in new[] { ("beta", source.ArtifactId), ("alpha", source.Path),
            ("alpha", "../" + source.ArtifactId), ("alpha", source.ArtifactId + "\n"), ("../alpha", source.ArtifactId) })
            await Assert.ThrowsAsync<VisionPipelineException>(() =>
                StudioCliImageBridge.ResolveAsync(workspace, [id], Storage, default));
    }

    [Theory]
    [InlineData("alpha ")]
    [InlineData("alpha.")]
    [InlineData("..")]
    [InlineData("team/alpha")]
    [InlineData(@"team\alpha")]
    public async Task InvalidWorkspaceSegmentsCannotReadOrStoreImages(string workspace)
    {
        var source = await UploadAsync();
        var storage = Storage;
        Assert.Null(await storage.ResolveLocalFileAsync(workspace, source.ArtifactId));
        await Assert.ThrowsAsync<VisionPipelineException>(() =>
            StudioCliImageBridge.ResolveAsync(workspace, [source.ArtifactId], storage, default));
        await using var stream = File.OpenRead(source.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.SaveAsync(workspace, stream, "image/png"));
    }

    [Fact]
    public async Task SanitizedWorkspaceAliasesCannotReadOrReplaceAnotherWorkspacesImage()
    {
        var source = await UploadAsync(workspace: "team a");
        var storage = Storage;
        await Assert.ThrowsAsync<VisionPipelineException>(() =>
            StudioCliImageBridge.ResolveAsync("team_a", [source.ArtifactId], storage, default));
        await using var stream = File.OpenRead(source.Path);
        await Assert.ThrowsAsync<VisionPipelineException>(() =>
            storage.SaveIdempotentAsync("team_a", source.ArtifactId, stream, "image/png"));
        var images = await StudioCliImageBridge.ResolveAsync("team a", [source.ArtifactId], storage, default);
        Assert.Equal(source.Path, Assert.Single(images).LocalPath);
    }

    [Fact]
    public async Task MetadataCannotRedirectToAnotherFile()
    {
        var source = await UploadAsync();
        var metadata = Path.ChangeExtension(source.Path, ".json");
        var other = await UploadAsync();
        var json = await File.ReadAllTextAsync(metadata);
        await File.WriteAllTextAsync(metadata, json.Replace(Path.GetFileName(source.Path), Path.GetFileName(other.Path)));
        await Assert.ThrowsAsync<VisionPipelineException>(() =>
            StudioCliImageBridge.ResolveAsync("alpha", [source.ArtifactId], Storage, default));
    }

    private sealed class Files(VisualArtifactLocalFile file) : IVisualArtifactLocalFileResolver
    {
        public Task<VisualArtifactLocalFile?> ResolveLocalFileAsync(string workspaceId, string artifactId, CancellationToken ct) =>
            Task.FromResult<VisualArtifactLocalFile?>(file with { ArtifactId = artifactId });
    }

    [Theory]
    [InlineData(1, 10 * 1024 * 1024 + 1, "image/png", VisionErrorCodes.RequestLimitExceeded)]
    [InlineData(3, 7 * 1024 * 1024, "image/jpeg", VisionErrorCodes.RequestLimitExceeded)]
    [InlineData(5, 1, "image/png", VisionErrorCodes.RequestLimitExceeded)]
    [InlineData(1, 1, "image/bmp", VisionErrorCodes.MediaInvalid)]
    public async Task RejectsInvalidOrUnpreparableImages(int count, int bytes, string mime, string code)
    {
        var path = Path.Combine(root, "source");
        using (var f = File.Create(path)) f.SetLength(bytes);
        var files = new Files(new("", path, mime, 1, 1, null));
        var ids = Enumerable.Range(0, count).Select(i => $"vision-{i:x32}").ToArray();
        var ex = await Assert.ThrowsAsync<VisionPipelineException>(() =>
            StudioCliImageBridge.ResolveAsync("alpha", ids, files, default));
        Assert.Equal(code, ex.Code);
    }

    [Theory]
    [InlineData(1, 11)]
    [InlineData(3, 7)]
    [InlineData(2, 10)]
    [InlineData(4, 5)]
    public async Task UsesImmutableDerivedJpegOnlyWhenOverBudget(int count, int sizeMb)
    {
        var originals = new List<VisualArtifactLocalFile>();
        for (var i = 0; i < count; i++) originals.Add(await UploadAsync(sizeMb * 1024 * 1024));
        var ids = originals.Select(s => s.ArtifactId).ToArray();
        var prepared = await StudioCliImageBridge.ResolveAsync("alpha", ids, Storage, default);
        Assert.Equal(ids, prepared.Select(i => i.ArtifactId));
        Assert.True(prepared.Sum(i => i.SizeBytes) <= CliImagePolicy.MaxTurnBytes);
        foreach (var (source, actual) in originals.Zip(prepared))
        {
            Assert.Equal(sizeMb * 1024 * 1024, new FileInfo(source.Path).Length);
            Assert.InRange(actual.SizeBytes, 1L, CliImagePolicy.MaxImageBytes);
            Assert.Equal(sizeMb > 10 || count * sizeMb > 20 ? "image/jpeg" : "image/png", actual.MimeType);
            Assert.Equal(actual.MimeType == "image/png", source.Path == actual.LocalPath);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(actual.LocalPath))), actual.Sha256);
        }
    }

    [Fact]
    public async Task BoundUserChatResolvesBothIdSourcesOnceAndKeepsEmptyText()
    {
        var first = await UploadAsync();
        var second = await UploadAsync();
        var context = new TurnExecutionContext("chat", "alpha", "turn", "command", "run", "agent",
            null, "", "actor", null, null, null, null!, null, null, null, null, null, null, null!,
            [first.ArtifactId, second.ArtifactId], null, [new LlmImagePart(first.ArtifactId)])
            { TraceId = null, ExecutionProvider = new("cli:codex", "v1") };
        var sink = new Capture(context.ToBridgeTurn());
        var bridge = new StudioCliImageBridge(sink, context, Storage);
        await foreach (var _ in bridge.ExecuteAsync(new(bridge.Turn, ""), default)) { }
        Assert.Equal("", sink.Input?.Text);
        Assert.Equal(new[] { first.Path, second.Path }, sink.Input!.Images!.Select(i => i.LocalPath));
    }

    private sealed class Capture(BridgeTurn turn) : IAgentRuntimeBridge
    {
        public BridgeTurn Turn => turn;
        public BridgeCapabilities Capabilities => BridgeCapabilities.ImageInput;
        public BridgeInput? Input { get; private set; }
        public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Input = input;
            await Task.Yield();
            yield break;
        }
    }
}
