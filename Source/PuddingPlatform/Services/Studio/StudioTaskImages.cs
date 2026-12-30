using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Core;
using PuddingCode.Tasks;
using PuddingPlatform.Services;

namespace PuddingHost.Services;

internal static class StudioTaskImages
{
    // This private pipe field is removed by the MCP adapter before projecting the text result.
    // Never expose paths or ask the CLI to open a path supplied by Markdown.
    internal static async Task<JsonElement> AttachAsync(IServiceProvider services, string workspace, JsonElement result,
        string? taskId, TaskPostPage? page, CancellationToken ct, bool includeRecent = true)
    {
        var images = services.GetService<ITaskImages>();
        if (images == null || services.GetService<IVisualArtifactLocalFileResolver>() is not { } resolver)
            return result;
        var ids = await images.ReadAsync(workspace, taskId, page, ct, includeRecent);
        if (ids.Count == 0) return result;
        try
        {
            var files = await StudioCliImageBridge.ResolveAsync(workspace, ids, resolver, ct);
            var content = new List<object>();
            foreach (var file in files)
            {
                await using var stream = File.OpenRead(file.LocalPath);
                if (stream.Length != file.SizeBytes) continue;
                var bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, ct);
                if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != file.Sha256) continue;
                content.Add(new { type = "image", mimeType = file.MimeType, data = bytes });
            }
            if (content.Count == 0) return result;
            var fields = result.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            fields["taskImageContent"] = JsonSerializer.SerializeToElement(content);
            return JsonSerializer.SerializeToElement(fields);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VisionPipelineException)
        {
            return result;
        }
    }
}
