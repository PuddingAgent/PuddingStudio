using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingAgentRuntimeBridge;
using PuddingCode.Core;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.ReleaseCenter;

namespace PuddingPlatform.Services.Tasks;

internal sealed partial class TaskImages(VisionArtifactStorageService storage,
    IDbContextFactory<PlatformDbContext> factory) : ITaskImages
{
    // Resolve only canonical Markdown references belonging to the already authorized workspace.
    // A task keeps its references in its own description, criteria and posts, including draft uploads.
    [GeneratedRegex(@"!\[[^\]\r\n]*\]\(/api/workspaces/([^/()\s]+)/vision-artifacts/(vision-[a-f0-9]{32})\)",
        RegexOptions.NonBacktracking)]
    private static partial Regex ImageLink();

    public async Task<IReadOnlyList<string>> ReadAsync(string workspace, string? taskId, TaskPostPage? page, CancellationToken ct, bool includeRecent = true)
    {
        if (page != null)
            return await ResolveAsync(workspace, page.Items.Select(p => p.Content), ct);
        if (string.IsNullOrEmpty(taskId)) return [];
        await using var db = await factory.CreateDbContextAsync(ct);
        var card = await db.WorkspaceTasks.Where(t => t.WorkspaceId == workspace && t.TaskId == taskId)
            .Select(t => new { t.Description, t.AcceptanceCriteria }).SingleOrDefaultAsync(ct);
        if (card == null) return [];
        if (!includeRecent)
            return await ResolveAsync(workspace, [card.Description, card.AcceptanceCriteria], ct);
        var recent = await db.TaskComments.Where(c => c.WorkspaceId == workspace && c.TaskId == taskId &&
                c.Content.Contains("/vision-artifacts/"))
            .OrderByDescending(c => c.Id).Select(c => c.Content).Take(CliImagePolicy.MaxImages).ToListAsync(ct);
        return await ResolveAsync(workspace, [card.Description, card.AcceptanceCriteria, .. recent], ct);
    }

    internal async Task<IReadOnlyList<string>> ResolveAsync(string workspace, IEnumerable<string?> fields, CancellationToken ct)
    {
        var key = Uri.EscapeDataString(workspace);
        var ids = fields.SelectMany(text => ImageLink().Matches(text ?? ""))
            .Where(match => match.Groups[1].Value == key).Select(match => match.Groups[2].Value)
            .Distinct(StringComparer.Ordinal).Take(16);
        var result = new List<string>();
        long remaining = CliImagePolicy.MaxTurnBytes;
        foreach (var id in ids)
        {
            try
            {
                var file = await storage.ResolveLocalFileAsync(workspace, id, ct);
                if (file == null || !CliImagePolicy.Allows(file.MimeType)) continue;
                var size = new FileInfo(file.Path).Length;
                var selected = id;
                if (size > CliImagePolicy.MaxImageBytes || size > remaining ||
                    file.Width > ImagePreprocessing.MaxOutputEdge || file.Height > ImagePreprocessing.MaxOutputEdge)
                {
                    var prepared = await storage.PrepareAsync(workspace, id,
                        new ImageProcessingOptions(MaxEdge: 1536, Format: "jpeg", Quality: 82), ct);
                    selected = prepared.ArtifactId;
                    var smaller = await storage.ResolveLocalFileAsync(workspace, selected, ct);
                    if (smaller == null) continue;
                    size = new FileInfo(smaller.Path).Length;
                }
                if (size is <= 0 or > CliImagePolicy.MaxImageBytes || size > remaining) continue;
                remaining -= size;
                result.Add(selected);
                if (result.Count == CliImagePolicy.MaxImages) break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VisionPipelineException)
            {
                // A deleted or unreadable screenshot must not block a task.
            }
        }
        return result;
    }

    public async Task CheckPostAsync(string workspace, string agent, string taskId, ActiveTaskRuntimeContext? active,
        bool manager, CancellationToken ct)
    {
        if (active != null && (active.WorkspaceId != workspace || active.AgentId != agent ||
            string.IsNullOrWhiteSpace(active.AssignmentId)))
            throw new TaskStoreException(TaskErrorCode.CapabilityMissing, "请核对本轮任务指派。");
        var (card, _) = await new TaskDiscussionService(factory).GetPeerCardAsync(workspace, taskId, agent,
            active?.TaskId, ct, active?.AssignmentId, canReadBoard: manager);
        if (card == null || (!manager && !card.CanComment))
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "无法在此任务中添加图片。");
    }

    public async Task<string> EmbedAsync(string workspace, string? directory, string content, string[] images, CancellationToken ct)
    {
        static TaskStoreException Invalid() => new(TaskErrorCode.PolicyInvalid,
            "请选择工作目录内的 PNG、JPEG、GIF 或 WebP 图片。最多 4 张，单张不超过 10 MB，合计不超过 20 MB，最长边 8192 像素。");
        if (images.Length > CliImagePolicy.MaxImages || string.IsNullOrWhiteSpace(directory) ||
            !Path.IsPathFullyQualified(directory)) throw Invalid();
        long total = 0;
        try
        {
            if (new DirectoryInfo(directory).LinkTarget != null) throw Invalid();
            for (int i = 0; i < images.Length; i++)
            {
                var relative = images[i];
                if (string.IsNullOrWhiteSpace(relative) || relative.Split('/', '\\').Any(segment =>
                    segment.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals(".git", StringComparison.OrdinalIgnoreCase))) throw Invalid();
                var path = ArtifactStorage.Resolve(directory, relative);
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length is <= 0 or > CliImagePolicy.MaxImageBytes ||
                    (total += input.Length) > CliImagePolicy.MaxTurnBytes) throw Invalid();
                var info = ImagePreprocessing.Inspect(path);
                if (!CliImagePolicy.Allows(info.MimeType) || Math.Max(info.Width, info.Height) > ImagePreprocessing.MaxOutputEdge ||
                    (long)info.Width * info.Height > ImagePreprocessing.MaxOutputPixels) throw Invalid();
                // Content-addressing keeps Markdown stable on operationId retries.
                var digest = await SHA256.HashDataAsync(input, ct);
                input.Position = 0;
                var saved = await storage.SaveIdempotentAsync(workspace, "vision-" + Convert.ToHexStringLower(digest)[..32],
                    input, info.MimeType, ct: ct);
                var markdown = $"![图 {i + 1}](/api/workspaces/{Uri.EscapeDataString(workspace)}/vision-artifacts/{saved.ArtifactId})";
                var slot = "{{image:" + (i + 1) + "}}";
                content = content.Contains(slot, StringComparison.Ordinal)
                    ? content.Replace(slot, markdown, StringComparison.Ordinal)
                    : content + "\n\n" + markdown;
            }
            return content;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArtifactException or
            VisionPipelineException or ArgumentException or NotSupportedException)
        {
            throw Invalid();
        }
    }
}
