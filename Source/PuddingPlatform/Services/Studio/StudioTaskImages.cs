using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Core;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingRuntime.Services.TaskTools;

namespace PuddingHost.Services;

internal static class StudioTaskImages
{
    // This private pipe field is removed by the MCP adapter before projecting the text result.
    // Never expose paths or ask the CLI to open a path supplied by Markdown.
    internal static async Task<JsonElement> AttachAsync(IServiceProvider services, string workspace, JsonElement result,
        string? taskId, TaskPostPage? page, CancellationToken ct, bool supportsVision, bool includeRecent = true,
        string? artifactId = null)
    {
        var images = services.GetRequiredService<ITaskImages>();
        var resolver = services.GetService<IVisualArtifactLocalFileResolver>();
        var batch = await images.ReadAsync(workspace, taskId, page, ct, includeRecent, artifactId, supportsVision);
        if (batch.Attached.Count == 0) return TaskImageProjection.Attach(result, batch);

        // A missing or changed file should only affect its own frame. Verify again at the pipe boundary.
        var content = new List<object>();
        var delivered = new List<TaskImageFrame>();
        var failed = new List<TaskImageInfo>();
        long remaining = CliImagePolicy.MaxTurnBytes;
        foreach (var frame in batch.Attached)
        {
            try
            {
                var file = (await StudioCliImageBridge.ResolveAsync(workspace, [frame.FrameId], resolver, ct)).Single();
                await using var stream = File.OpenRead(file.LocalPath);
                if (stream.Length != file.SizeBytes || stream.Length > remaining) throw new IOException();
                var bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, ct);
                if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != file.Sha256)
                    throw new IOException();
                remaining -= bytes.Length;
                content.Add(new { type = "image", mimeType = file.MimeType, data = bytes });
                delivered.Add(frame);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VisionPipelineException)
            {
                failed.Add(frame.Source);
            }
        }
        if (failed.Count > 0)
        {
            var warning = $"有 {failed.Count} 张图片未能传输，请检查原图。artifactId：{string.Join("、", failed.Select(i => i.ArtifactId))}";
            batch = new(delivered, [.. batch.Omitted, .. failed], (batch.Notice + "\n" + warning).Trim());
        }
        var projected = TaskImageProjection.Attach(result, batch);
        if (content.Count == 0) return projected;
        var fields = projected.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        fields["taskImageContent"] = JsonSerializer.SerializeToElement(content);
        return JsonSerializer.SerializeToElement(fields);
    }
}
