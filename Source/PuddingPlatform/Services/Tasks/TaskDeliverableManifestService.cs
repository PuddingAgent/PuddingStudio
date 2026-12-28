using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingDeliverables;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

internal sealed record TaskDeliverableManifest(string WorkspaceId, string TaskId, long DeliveryRevision,
    string Scope, DateTimeOffset GeneratedAtUtc, bool Truncated, DeliverableSummary Summary,
    IReadOnlyList<TaskDeliverableItem> Items);

internal sealed record DeliverableSummary(int TotalCount, int TextCount, int FileCount, int DirectoryCount,
    int ExternalCount, int AvailableCount, int MissingCount, long TotalDownloadableBytes);

internal sealed record DeliverableTarget(string Type, string? Path = null, string? CommentId = null);

internal sealed record TaskDeliverableItem(string Id, string Kind, string Source, string Label,
    string? CommentId, string? AuthorId, DateTimeOffset CreatedAtUtc, bool IsFormalDeliverable)
{
    public string? Path { get; init; }
    public string? Content { get; init; }
    public string? Url { get; init; }
    public long? SizeBytes { get; init; }
    public DateTimeOffset? LastModifiedUtc { get; init; }
    public int? ChildCount { get; init; }
    public bool ChildCountTruncated { get; init; }
    public string? PreviewKind { get; init; }
    public string Status { get; init; } = "available";
    public bool Exists => Status == "available";
    public bool Downloadable { get; init; }
    public bool Previewable { get; init; }
    public DeliverableTarget? DownloadTarget { get; init; }
    public List<string> MentionedInCommentIds { get; } = [];

    // Keep the exact authorized root for ZIP, even when two worktrees contain the same relative name.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? FullPath { get; init; }
}

internal sealed record DeliverableWorkspace(PuddingDataPaths Paths, WorkspacePathValidator Validator,
    string WorkspaceId, string? Project, string DisplayKey)
{
    internal string? RootId { get; init; }

    internal Task<(ResolvedDeliverableFile? File, DeliverableError? Error)> OpenAsync(string path, CancellationToken ct) =>
        DeliverablePathResolver.OpenFileAsync(Paths, Validator, WorkspaceId, Project, path, ct, RootId);

    internal Task<(ResolvedDeliverableDirectory? Dir, DeliverableError? Error)> DirectoryAsync(string path, CancellationToken ct) =>
        DeliverablePathResolver.ResolveDirectoryAsync(Paths, Validator, WorkspaceId, Project, path, ct, RootId);

    internal static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool Hidden(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static bool Visible(FileSystemInfo child) =>
        (child.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0 &&
        DeliverablePathResolver.ValidSegment(child.Name);
}

/// <summary>Per-request read model. Never accept a path or a previously serialized item from an archive caller.</summary>
internal sealed partial class TaskDeliverableManifestService(IDbContextFactory<PlatformDbContext> factory,
    PuddingDataPaths paths, WorkspacePathValidator validator)
{
    private const int ProbeLimit = 100;
    private sealed record ManifestPost(string CommentId, string? Author, DateTimeOffset Created,
        string Content, bool Formal, string? FileName, int? Size);
    internal sealed record ManifestResult(TaskDeliverableManifest Manifest, DeliverableWorkspace Workspace);

    internal async Task<ManifestResult?> ReadAsync(string workspaceId, string taskId, string actor, bool admin,
        string scope, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await (from t in db.WorkspaceTasks join w in db.Workspaces on t.WorkspaceId equals w.WorkspaceId
            where t.WorkspaceId == workspaceId && t.TaskId == taskId && w.IsEnabled
            select new { t.DisplayKey, t.DeliveryRevision, t.CurrentGateRunId, w.ProjectBasePath }).SingleOrDefaultAsync(ct);
        if (task == null) return null;
        var workspace = new DeliverableWorkspace(paths, validator, workspaceId, task.ProjectBasePath, task.DisplayKey);

        // Only the existing signed snapshot reader may release restricted files. Never parse the diff.
        var delivery = await new TaskDeliveryReader(factory, new(factory, new())).ReadAsync(workspaceId, taskId,
            actor, admin, includePosts: admin && task.CurrentGateRunId != null, ct);
        var comments = db.TaskComments.Where(c => c.WorkspaceId == workspaceId && c.TaskId == taskId);
        var latest = scope == "latest" ? await (from c in comments
            join d in db.TaskPostDetails on c.CommentId equals d.CommentId
            where d.Deliverable select (long?)c.Id).MaxAsync(ct) : null;

        // length(blob) is computed by SQLite. Neither the manifest nor preflight materializes attachments.
        var posts = from c in comments
                    join detail in db.TaskPostDetails on c.CommentId equals detail.CommentId into details
                    from d in details.DefaultIfEmpty()
                    where latest == null || c.Id == latest || (c.Id > latest && d != null && d.FileData != null)
                    orderby c.Id descending
                    select new ManifestPost(c.CommentId, c.AuthorId, c.CreatedAtUtc, c.Content,
                        d != null && d.Deliverable, d.FileName, d == null || d.FileData == null ? null : d.FileData.Length);

        var items = new Dictionary<string, TaskDeliverableItem>(StringComparer.Ordinal);
        var probes = new Dictionary<string, TaskDeliverableItem>(DeliverableWorkspace.PathComparer);
        bool truncated = false;
        string Id(string prefix, string key) => prefix + ":" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{workspaceId}\0{taskId}\0{key}")))[..24];

        void Add(TaskDeliverableItem item)
        {
            if (!items.TryGetValue(item.Id, out var current)) items.Add(item.Id, current = item);
            if (item.CommentId is { } id && !current.MentionedInCommentIds.Contains(id))
                current.MentionedInCommentIds.Add(id);
        }

        async Task Candidate(DeliverableCandidate candidate, ManifestPost? post)
        {
            ct.ThrowIfCancellationRequested();
            var source = post == null ? "verification_evidence" : post.Formal ? "deliverable_comment" : "discussion_comment";
            var seed = new TaskDeliverableItem("", "file", source, "", post?.CommentId, post?.Author,
                post?.Created ?? delivery.Signature?.SignedAtUtc ?? delivery.SnapshotAtUtc, post?.Formal ?? true);
            if (candidate.IsExternal)
            {
                if (Uri.TryCreate(candidate.Path, UriKind.Absolute, out var link) &&
                    link.Scheme is "http" or "https" && link.UserInfo.Length == 0 && link.Host.Length != 0)
                    Add(seed with { Id = Id("url", link.AbsoluteUri), Kind = "external",
                        Label = link.Host, Url = link.AbsoluteUri, Path = link.AbsoluteUri });
                return;
            }
            var raw = candidate.Path.Replace('\\', '/');
            if (!probes.TryGetValue(raw, out var item))
            {
                if (probes.Count == ProbeLimit) { truncated = true; return; }
                item = await InspectAsync(workspace, raw, seed, ct);
                var key = item.FullPath ?? raw;
                item = item with { Id = Id(item.Kind == "directory" ? "wsd" : "wsf",
                    OperatingSystem.IsWindows() ? key.ToUpperInvariant() : key) };
                probes.Add(raw, item);
            }
            Add(item with { CommentId = post?.CommentId });
        }

        await foreach (var post in posts.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (post.Size is { } size && post.FileName is { } name && DeliverablePathResolver.ValidSegment(name))
            {
                var media = DeliverableMediaCatalog.Classify(name);
                Add(new("att:" + post.CommentId, "file", "attachment", name, post.CommentId,
                    post.Author, post.Created, post.Formal)
                {
                    SizeBytes = size, LastModifiedUtc = post.Created, PreviewKind = media.Kind,
                    Downloadable = size <= DeliverableLimits.MaxDownloadBytes,
                    Previewable = media.Kind == "image" && size <= DeliverablePreview.ImageLimit,
                    DownloadTarget = new("task_attachment", CommentId: post.CommentId)
                });
            }
            if (post.Formal)
                Add(new("text:" + post.CommentId, "text", "deliverable_comment", "交付结论", post.CommentId,
                    post.Author, post.Created, true) { Content = Redact(post.Content), Previewable = true, PreviewKind = "markdown" });
            else if (latest != null) continue;
            try
            {
                foreach (var candidate in DeliverablePathExtractor.Extract(post.Content))
                    await Candidate(candidate, post);
            }
            catch (RegexMatchTimeoutException) { truncated = true; }
        }
        foreach (var candidate in Evidence(delivery, admin))
            await Candidate(candidate, null);

        var rows = items.Values.ToArray();
        var summary = new DeliverableSummary(rows.Length, rows.Count(i => i.Kind == "text"),
            rows.Count(i => i.Kind == "file"), rows.Count(i => i.Kind == "directory"),
            rows.Count(i => i.Kind == "external"), rows.Count(i => i.Exists), rows.Count(i => i.Status == "missing"),
            rows.Where(i => i.Downloadable).Sum(i => i.SizeBytes ?? 0));
        return new(new(workspaceId, taskId, task.DeliveryRevision, scope, DateTimeOffset.UtcNow,
            truncated, summary, rows), workspace);
    }

    internal static IEnumerable<DeliverableCandidate> Evidence(TaskDeliverySnapshot delivery, bool admin)
    {
        foreach (var reference in delivery.Checks.SelectMany(check => check.EvidenceRefs))
        {
            if (reference.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var path = reference[5..].Replace('\\', '/');
                if (path.StartsWith("///")) path = path[2..];
                if (path.Length > 3 && path[0] == '/' && path[2] == ':') path = path[1..];
                yield return new(Uri.UnescapeDataString(path), false);
            }
            else if (Uri.TryCreate(reference, UriKind.Absolute, out var link) && link.Scheme is "http" or "https")
                yield return new(link.AbsoluteUri, true);
        }
        if (admin && delivery.Signature?.Files is { } files)
            foreach (var file in files) yield return new(file, false);
    }

    private static async Task<TaskDeliverableItem> InspectAsync(DeliverableWorkspace workspace, string raw,
        TaskDeliverableItem seed, CancellationToken ct)
    {
        var unavailable = seed with { Label = "路径不可用", Status = "unavailable" };
        var hint = raw.EndsWith('/');
        var (file, error) = await workspace.OpenAsync(raw, ct);
        if (file != null)
        {
            await using var stream = file.Stream;
            if (DeliverableWorkspace.Hidden(file.FullPath)) return unavailable;
            var media = DeliverableMediaCatalog.Classify(file.DisplayName);
            var preview = media.Kind switch
            {
                "office" => file.Length <= DeliverableLimits.MaxOoxmlFileBytes,
                "image" => file.Length <= DeliverablePreview.ImageLimit,
                "pdf" => file.Length <= DeliverableLimits.MaxInlinePdfBytes,
                _ => media.IsText && file.Length <= DocumentPreviewPathPolicy.MaxContentBytes
            };
            // A relative download must resolve to this exact file, never the namesake in another root.
            var canUseRelativePath = !Path.IsPathRooted(raw) || await SameTargetAsync(workspace, file, ct);
            return seed with
            {
                Label = file.DisplayName, FullPath = file.FullPath, Path = file.NormalizedPath,
                SizeBytes = file.Length, LastModifiedUtc = file.LastWriteTimeUtc, PreviewKind = media.Kind,
                Previewable = preview && canUseRelativePath, Downloadable = file.Length <= DeliverableLimits.MaxDownloadBytes,
                DownloadTarget = canUseRelativePath ? new("workspace_file", file.NormalizedPath) : null
            };
        }
        var (dir, dirError) = await workspace.DirectoryAsync(raw, ct);
        if (dir != null)
        {
            try
            {
                if (DeliverableWorkspace.Hidden(dir.FullPath) && dir.NormalizedPath != ".work") return unavailable;
                var children = new DirectoryInfo(dir.FullPath).EnumerateFileSystemInfos().Take(101).ToArray();
                return seed with
                {
                    Kind = "directory", Label = Path.GetFileName(dir.FullPath), FullPath = dir.FullPath,
                    Path = dir.NormalizedPath, ChildCount = children.Take(100).Count(DeliverableWorkspace.Visible),
                    ChildCountTruncated = children.Length > 100, Downloadable = true,
                    DownloadTarget = new("directory_zip", dir.NormalizedPath)
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return unavailable; }
        }
        // The resolver deliberately reports links and inaccessible objects as not found. Show "missing"
        // only for a genuine miss inside an authorized root, without following a reparse point.
        if (dirError?.ErrorCode != DocumentPreviewErrorCodes.NotFound ||
            (!hint && error?.ErrorCode != DocumentPreviewErrorCodes.NotFound)) return unavailable;
        var path = raw.TrimEnd('/');
        var rooted = Path.IsPathRooted(path);
        var root = workspace.Project;
        if (string.IsNullOrWhiteSpace(root))
            root = workspace.WorkspaceId == "default" ? DocumentPreviewPathPolicy.ResolveRoot() : null;
        root ??= workspace.Paths.WorkspaceRoot(workspace.WorkspaceId);
        var full = rooted ? Path.GetFullPath(path) : Path.GetFullPath(path, root);
        DocumentPreviewPathPolicy.IsRegularPath(full, false, out var missing);
        if (!missing) return unavailable;
        var label = Path.GetFileName(full);
        var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal)) relative = label;
        return seed with { Kind = hint ? "directory" : "file", Status = "missing", Label = label,
            Path = relative, FullPath = full };
    }

    private static async Task<bool> SameTargetAsync(DeliverableWorkspace workspace, ResolvedDeliverableFile file,
        CancellationToken ct)
    {
        var (relative, _) = await workspace.OpenAsync(file.NormalizedPath, ct);
        if (relative == null) return false;
        await relative.Stream.DisposeAsync();
        return DeliverableWorkspace.PathComparer.Equals(file.FullPath, relative.FullPath);
    }

    // Conclusions are exported too. Do not reintroduce host paths via their Markdown or code spans.
    private static string Redact(string content)
    {
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var decoded = Uri.UnescapeDataString(lines[i]).Replace('\\', '/');
            var match = PhysicalPath().Match(decoded);
            if (!match.Success) continue;
            var prefix = decoded.Length == lines[i].Length ? lines[i][..match.Index] : "";
            lines[i] = prefix + "（本地路径已隐藏）";
        }
        return string.Join('\n', lines);
    }

    [GeneratedRegex(@"(?i)[a-z]:/(?:[^/]|$)|(?:^|[^:])//|(?:^|[\s(=：:""'<\x60])/[^/]|\.\./|\.git/|agents/",
        RegexOptions.NonBacktracking)]
    private static partial Regex PhysicalPath();
}
