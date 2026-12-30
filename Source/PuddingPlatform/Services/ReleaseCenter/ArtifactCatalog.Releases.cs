using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.ReleaseCenter;

public sealed record CreateArtifactRelease(string Tag, string Title, bool IsPrerelease = false,
    string? NotesMarkdown = null, string[]? ArtifactIds = null, bool? Publish = null);

public sealed partial class ArtifactCatalog
{
    internal async Task<ArtifactRelease> ReleaseAsync(ArtifactAccess user, string id, CancellationToken ct)
    {
        var release = await db.Set<ArtifactRelease>().SingleOrDefaultAsync(
            r => r.WorkspaceId == user.Workspace && r.ReleaseId == id, ct) ?? throw ArtifactException.Missing();
        if (release.PublishedAtUtc == null ? !user.Upload : !user.CanDownload(release.IsPrerelease ? "prerelease" : "release"))
            throw ArtifactException.Denied();
        return release;
    }

    internal async Task<(List<ArtifactRelease> Items, int Total)> ReleasesAsync(ArtifactAccess user,
        int page, int pageSize, CancellationToken ct)
    {
        var offset = Offset(page, pageSize);
        var query = db.Set<ArtifactRelease>().AsNoTracking().Where(r => r.WorkspaceId == user.Workspace &&
            (r.PublishedAtUtc != null || user.Upload) && (!r.IsPrerelease || user.Prerelease));
        var total = await query.CountAsync(ct);
        return (await query.OrderByDescending(r => r.PublishedAtUtc).ThenBy(r => r.ReleaseId)
            .Skip(offset).Take(pageSize).ToListAsync(ct), total);
    }

    internal Task<List<ArtifactFile>> ReleaseFilesAsync(ArtifactAccess user, string id, CancellationToken ct) =>
        Visible(user).AsNoTracking().Where(x => x.ReleaseId == id).OrderBy(x => x.Name).ToListAsync(ct);

    internal async Task<ArtifactRelease> CreateAsync(ArtifactAccess user, CreateArtifactRelease input, CancellationToken ct)
    {
        user.RequirePublisher(input.IsPrerelease);
        var ids = input.ArtifactIds ?? [];
        if (string.IsNullOrWhiteSpace(input.Tag) || input.Tag.Length > 128 || string.IsNullOrWhiteSpace(input.Title) ||
            input.Title.Length > 256 || input.NotesMarkdown?.Length > 65536 || ids.Length > 200 ||
            ids.Distinct().Count() != ids.Length || ids.Any(string.IsNullOrWhiteSpace))
            throw ArtifactException.Invalid("请检查版本号、标题、说明和制成品列表。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var tag = input.Tag.Trim();
        if (await db.Set<ArtifactRelease>().AnyAsync(r => r.WorkspaceId == user.Workspace && r.Tag == tag, ct))
            throw ArtifactException.Conflict("版本号已存在，请更换版本号。");
        var files = await Files(user.Workspace).Where(x => ids.Contains(x.ArtifactId)).ToListAsync(ct);
        if (files.Count != ids.Length) throw ArtifactException.Missing();
        if (files.Any(x => x.ReleaseId != null || x.Channel == "release" && input.IsPrerelease))
            throw ArtifactException.Conflict("不能重复挂载制成品或将正式版降为预发布版。");
        if (!user.Publish && files.Any(x => x.Channel == "release")) throw ArtifactException.Denied();
        var release = new ArtifactRelease
        {
            WorkspaceId = user.Workspace, ReleaseId = Guid.NewGuid().ToString("N"), Tag = tag, Title = input.Title.Trim(),
            NotesMarkdown = input.NotesMarkdown?.Trim() ?? "", IsPrerelease = input.IsPrerelease
        };
        db.Add(release);
        foreach (var file in files) file.ReleaseId = release.ReleaseId;
        if (input.Publish ?? files.Count > 0) await PromoteAsync(user, release, files, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return release;
    }

    internal async Task<ArtifactRelease> PublishAsync(ArtifactAccess user, string id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var release = await ReleaseAsync(user, id, ct);
        user.RequirePublisher(release.IsPrerelease);
        if (release.PublishedAtUtc != null) throw ArtifactException.Conflict("此版本已经发布。");
        var files = await Files(user.Workspace).Where(x => x.ReleaseId == id).ToListAsync(ct);
        await PromoteAsync(user, release, files, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return release;
    }

    private async Task PromoteAsync(ArtifactAccess user, ArtifactRelease release, List<ArtifactFile> files,
        CancellationToken ct)
    {
        if (files.Count == 0) throw ArtifactException.Invalid("请先添加未过期的制成品。");
        if (release.NotesMarkdown.Length == 0)
        {
            var ids = files.Select(x => x.TaskId).OfType<string>().Distinct().ToArray();
            var closed = await db.WorkspaceTasks.Where(t => t.WorkspaceId == user.Workspace &&
                ids.Contains(t.TaskId) && t.Status == WorkspaceTaskStatus.Completed)
                .OrderBy(t => t.TaskNumber).ThenBy(t => t.SubtaskNumber)
                .Select(t => new { t.DisplayKey, t.Title }).ToListAsync(ct);
            release.NotesMarkdown = string.Join("\n", closed.Select(t => $"- {t.DisplayKey} {t.Title}"));
        }
        release.PublishedBy = user.Actor;
        release.PublishedAtUtc = clock.GetUtcNow();
        foreach (var file in files) file.Channel = release.IsPrerelease ? "prerelease" : "release";
    }
}
