using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingAgentRuntimeBridge;
using PuddingCode.Core;
using PuddingCode.Platform;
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

    public async Task<TaskImageBatch> ReadAsync(string workspace, string? taskId, TaskPostPage? page, CancellationToken ct,
        bool includeRecent = true, string? artifactId = null, bool supportsVision = true,
        IReadOnlyList<string>? existing = null)
    {
        if (artifactId != null && !ConversationContentValidator.IsVisionArtifactId(artifactId))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请使用图片清单中的 artifact_id。");

        var key = Uri.EscapeDataString(workspace);
        var references = new Dictionary<string, string?>(StringComparer.Ordinal);
        void Collect(string? text, string? commentId = null)
        {
            foreach (Match match in ImageLink().Matches(text ?? ""))
            {
                var id = match.Groups[2].Value;
                if (match.Groups[1].Value == key && (artifactId == null || id == artifactId))
                    references.TryAdd(id, commentId);
            }
        }

        if (page != null)
        {
            foreach (var post in page.Items.OrderByDescending(p => p.Sequence)) Collect(post.Content, post.CommentId);
        }
        else if (!string.IsNullOrEmpty(taskId))
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var card = await db.WorkspaceTasks.Where(t => t.WorkspaceId == workspace && t.TaskId == taskId)
                .Select(t => new { t.Description, t.AcceptanceCriteria }).SingleOrDefaultAsync(ct);
            if (card != null)
            {
                Collect(card.Description);
                Collect(card.AcceptanceCriteria);
                if (includeRecent && (artifactId == null || references.Count == 0))
                {
                    // Stream only matching posts. Do not truncate history before collecting omitted IDs.
                    var needle = "/vision-artifacts/" + artifactId;
                    var posts = db.TaskComments.Where(c => c.WorkspaceId == workspace && c.TaskId == taskId &&
                        c.Content.Contains(needle)).OrderByDescending(c => c.Id).Select(c => new { c.CommentId, c.Content });
                    await foreach (var post in posts.AsAsyncEnumerable().WithCancellation(ct))
                    {
                        Collect(post.Content, post.CommentId);
                        if (artifactId != null && references.Count != 0) break;
                    }
                }
            }
        }
        if (artifactId != null && references.Count == 0)
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "此任务中找不到该图片。");
        return await SelectAsync(workspace, references, supportsVision, existing, ct);
    }

    private async Task<TaskImageBatch> SelectAsync(string workspace, Dictionary<string, string?> references,
        bool supportsVision, IReadOnlyList<string>? existing, CancellationToken ct)
    {
        var frames = new List<TaskImageFrame>();
        var omitted = new List<TaskImageInfo>();
        var failed = new List<string>();
        void Unavailable(TaskImageInfo info)
        {
            failed.Add(info.ArtifactId);
            omitted.Add(info);
        }

        long remaining = CliImagePolicy.MaxTurnBytes;
        foreach (var id in existing ?? [])
        {
            references.Remove(id);
            // Existing native parts own their slots. If their size cannot be established, reserve the whole budget.
            if (!supportsVision || remaining <= 0) continue;
            try
            {
                var file = await storage.ResolveLocalFileAsync(workspace, id, ct);
                remaining = file == null ? 0 : remaining - new FileInfo(file.Path).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VisionPipelineException)
            {
                remaining = 0;
            }
        }

        foreach (var (id, commentId) in references)
        {
            ct.ThrowIfCancellationRequested();
            var info = new TaskImageInfo(id, commentId, null, null);
            try
            {
                var file = await storage.ResolveLocalFileAsync(workspace, id, ct);
                if (file == null || !CliImagePolicy.Allows(file.MimeType))
                {
                    Unavailable(info);
                    continue;
                }
                var size = new FileInfo(file.Path).Length;
                info = new(id, commentId, file.MimeType, size);
                if (!supportsVision || frames.Count + (existing?.Count ?? 0) >= CliImagePolicy.MaxImages)
                {
                    omitted.Add(info);
                    continue;
                }
                var selected = id;
                if (size > CliImagePolicy.MaxImageBytes || file.Width > ImagePreprocessing.MaxOutputEdge ||
                    file.Height > ImagePreprocessing.MaxOutputEdge)
                {
                    var prepared = await storage.PrepareAsync(workspace, id,
                        new ImageProcessingOptions(MaxEdge: 1536, Format: "jpeg", Quality: 82), ct);
                    selected = prepared.ArtifactId;
                    var smaller = await storage.ResolveLocalFileAsync(workspace, selected, ct);
                    size = smaller == null ? 0 : new FileInfo(smaller.Path).Length;
                }
                if (size is <= 0 or > CliImagePolicy.MaxImageBytes)
                {
                    Unavailable(info);
                    continue;
                }
                if (size > remaining)
                {
                    omitted.Add(info);
                    continue;
                }
                remaining -= size;
                frames.Add(new(info, selected));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VisionPipelineException)
            {
                Unavailable(info);
            }
        }
        var notices = new List<string>();
        if (!supportsVision && omitted.Count > 0)
            notices.Add($"含 {omitted.Count} 张图，当前模型或驱动不支持读图，请勿猜测图片内容。artifactId：{string.Join("、", omitted.Select(i => i.ArtifactId))}");
        if (failed.Count > 0)
            notices.Add($"有 {failed.Count} 张图片无法加载，请检查原图。artifactId：{string.Join("、", failed)}");
        if (supportsVision && omitted.Count > failed.Count)
            notices.Add("部分图片超出本轮预算，可用 manage_tasks(action=read_image, task_id, artifact_id) 逐张补读。");
        return new(frames, omitted, notices.Count == 0 ? null : string.Join("\n", notices));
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

    public async Task<string> EmbedAsync(string workspace, string? directory, string content, string[] images, CancellationToken ct) =>
        (await EmbedAsync(workspace, directory, new TaskImageFields(content, null), images, ct)).Description!;

    // One upload pass, one byte budget and one slot sequence shared by both editable fields.
    public async Task<TaskImageFields> EmbedAsync(string workspace, string? directory, TaskImageFields fields,
        string[] images, CancellationToken ct)
    {
        static TaskStoreException Invalid() => new(TaskErrorCode.PolicyInvalid,
            "请使用工作目录内的相对路径，不能包含 ..、绝对路径或链接。仅支持 PNG、JPEG、GIF 或 WebP。最多 4 张，单张不超过 10 MB，合计不超过 20 MB，最长边 8192 像素。");
        if (images.Length > CliImagePolicy.MaxImages || string.IsNullOrWhiteSpace(directory) ||
            !Path.IsPathFullyQualified(directory)) throw Invalid();
        var (body, criteria) = fields;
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
                if (body?.Contains(slot, StringComparison.Ordinal) == true || criteria?.Contains(slot, StringComparison.Ordinal) == true)
                {
                    body = body?.Replace(slot, markdown, StringComparison.Ordinal);
                    criteria = criteria?.Replace(slot, markdown, StringComparison.Ordinal);
                }
                else if (body == null && criteria != null)
                    criteria = Append(criteria, markdown);
                else
                    body = Append(body, markdown);
            }
            return new(body, criteria);

            static string Append(string? text, string markdown) => string.IsNullOrEmpty(text) ? markdown : text + "\n\n" + markdown;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArtifactException or
            VisionPipelineException or ArgumentException or NotSupportedException)
        {
            throw Invalid();
        }
    }
}
