using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Services;

namespace PuddingHost.Services;

/// <summary>Bind the accepted artifact IDs to local files at dispatch, never to paths from a request.</summary>
internal sealed class StudioCliImageBridge(IAgentRuntimeBridge inner, TurnExecutionContext context,
    IVisualArtifactLocalFileResolver? resolver) : IAgentRuntimeBridge
{
    public BridgeTurn Turn => inner.Turn;
    public BridgeCapabilities Capabilities => inner.Capabilities;

    public ValueTask DecideApprovalAsync(BridgeApproval approval, string actorId, bool allow, CancellationToken ct) =>
        inner.DecideApprovalAsync(approval, actorId, allow, ct);

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(inner);
        if (input.Images is { Count: > 0 }) throw new UnauthorizedAccessException("Unexpected image paths.");
        // VisualArtifactIds is usually a projection of ContentParts. Preserve part order
        // (including repeated pictures) without sending the projection a second time.
        var parts = context.ContentParts?.OfType<LlmImagePart>().Select(p => p.ArtifactId)
            .Take(CliImagePolicy.MaxImages + 1).ToArray() ?? [];
        var ids = parts.Concat((context.VisualArtifactIds ?? []).Where(id => !parts.Contains(id, StringComparer.Ordinal)))
            .Take(CliImagePolicy.MaxImages + 1).ToArray();
        if (ids.Length > 0)
        {
            BridgeFailure? failure = null;
            try
            {
                if (!Capabilities.HasFlag(BridgeCapabilities.ImageInput))
                    failure = new("cli.images_unsupported", "当前智能体不支持图片，请移除图片或更换智能体。");
                else
                    input = input with { Images = await ResolveAsync(context.WorkspaceId, ids, resolver, ct) };
            }
            catch (VisionPipelineException ex) { failure = new(ex.Code, ex.UserMessage); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = new("cli.images_invalid", "图片文件不可用，请重新上传。");
            }
            if (failure != null)
            {
                yield return new(Turn, 1, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(failure));
                yield break;
            }
        }
        await foreach (var item in inner.ExecuteAsync(input, ct).WithCancellation(ct)) yield return item;
    }

    internal static async Task<IReadOnlyList<BridgeImageAttachment>> ResolveAsync(string workspaceId,
        IReadOnlyList<string> ids, IVisualArtifactLocalFileResolver? files, CancellationToken ct)
    {
        if (ids.Count > CliImagePolicy.MaxImages) throw Limit();
        if (files == null || string.IsNullOrWhiteSpace(workspaceId) || workspaceId is "." or ".." ||
            workspaceId.IndexOfAny(['/', '\\']) >= 0)
            throw new VisionPipelineException(VisionErrorCodes.ArtifactForbidden, "Invalid workspace.");
        var sources = new List<(VisualArtifactLocalFile File, long Bytes)>();
        foreach (var id in ids) sources.Add(await ReadAsync(id));

        // Only reduce oversized originals. When the combined budget is exceeded, cap large
        // images at an equal share and leave small originals unchanged.
        var budget = sources.Sum(s => s.Bytes) > CliImagePolicy.MaxTurnBytes
            ? Math.Min(CliImagePolicy.MaxImageBytes, CliImagePolicy.MaxTurnBytes / sources.Count)
            : CliImagePolicy.MaxImageBytes;
        var images = new List<BridgeImageAttachment>();
        long total = 0;
        foreach (var (source, size) in sources)
        {
            var file = source;
            if (size > budget)
            {
                if (files is not VisionArtifactStorageService storage) throw Limit();
                var prepared = await storage.PrepareAsync(workspaceId, source.ArtifactId,
                    new ImageProcessingOptions(MaxEdge: 1536, Format: "jpeg", Quality: 82), ct);
                (file, _) = await ReadAsync(prepared.ArtifactId);
            }
            await using var stream = File.OpenRead(file.Path);
            if (stream.Length is <= 0 or > CliImagePolicy.MaxImageBytes ||
                (total += stream.Length) > CliImagePolicy.MaxTurnBytes) throw Limit();
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            images.Add(new(source.ArtifactId, file.Path, file.MimeType, stream.Length, digest, file.Width, file.Height));
        }
        return images;

        async Task<(VisualArtifactLocalFile, long)> ReadAsync(string id)
        {
            if (!ConversationContentValidator.IsVisionArtifactId(id))
                throw new VisionPipelineException(VisionErrorCodes.SourceInvalid, "Invalid image reference.");
            var file = await files.ResolveLocalFileAsync(workspaceId, id, ct);
            if (file == null || file.ArtifactId != id || !Path.IsPathFullyQualified(file.Path) ||
                !File.Exists(file.Path) || File.GetAttributes(file.Path).HasFlag(FileAttributes.ReparsePoint))
                throw new VisionPipelineException(VisionErrorCodes.ArtifactMissing, "Image unavailable in this workspace.");
            if (!CliImagePolicy.Allows(file.MimeType))
                throw new VisionPipelineException(VisionErrorCodes.MediaInvalid, "Unsupported image format.",
                    userMessage: "请使用 PNG、JPEG、WebP 或 GIF 图片。");
            return (file, new FileInfo(file.Path).Length);
        }

        static VisionPipelineException Limit() => new(VisionErrorCodes.RequestLimitExceeded, "CLI image limit exceeded.",
            userMessage: "每轮最多 4 张图片，压缩后每张最多 10 MB、合计最多 20 MB。请缩小图片或分批发送。");
    }
}
