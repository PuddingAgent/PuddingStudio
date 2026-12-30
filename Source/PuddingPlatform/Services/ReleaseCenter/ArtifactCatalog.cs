using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.ReleaseCenter;

internal sealed record ArtifactMetadata(string? TaskId = null, string? Platform = null, string? Version = null,
    string? CommitSha = null, string? Channel = null, string? ReleaseId = null, DateTimeOffset? ExpiresAtUtc = null);

public sealed record ArtifactFilter(string? Platform = null, string? Channel = null, string? TaskId = null,
    string? ReleaseId = null, int Page = 1, int PageSize = 30);

public sealed partial class ArtifactCatalog(PlatformDbContext db, ArtifactStorage storage, TimeProvider clock)
{
    internal Task<ArtifactAccess> AccessAsync(string ws, string actor, CancellationToken ct) =>
        ArtifactAccess.ResolveAsync(db, ws, actor, ct);

    private IQueryable<ArtifactFile> Files(string ws)
    {
        var now = clock.GetUtcNow();
        return db.Set<ArtifactFile>().Where(x => x.WorkspaceId == ws &&
            (x.ExpiresAtUtc == null || x.ExpiresAtUtc > now));
    }

    private IQueryable<ArtifactFile> Visible(ArtifactAccess user) =>
        Files(user.Workspace).Where(x => x.Channel == "release" ||
            (user.Prerelease && x.Channel == "prerelease") || (user.Upload && x.Channel == "build"));

    internal async Task<ArtifactFile> GetAsync(ArtifactAccess user, string id, CancellationToken ct)
    {
        var file = await Files(user.Workspace).AsNoTracking().SingleOrDefaultAsync(x => x.ArtifactId == id, ct)
            ?? throw ArtifactException.Missing();
        return user.CanDownload(file.Channel) ? file : throw ArtifactException.Denied();
    }

    private static int Offset(int page, int size) => page is > 0 and <= 1000000 && size is > 0 and <= 100
        ? (page - 1) * size : throw ArtifactException.Invalid("请使用有效的页码，每页最多 100 条。");

    internal async Task<(List<ArtifactFile> Items, int Total)> ListAsync(ArtifactAccess user, ArtifactFilter filter,
        CancellationToken ct)
    {
        var offset = Offset(filter.Page, filter.PageSize);
        var query = Visible(user).AsNoTracking();
        if (filter.Platform != null) query = query.Where(x => x.Platform == filter.Platform);
        if (filter.Channel != null) query = query.Where(x => x.Channel == filter.Channel);
        if (filter.TaskId != null) query = query.Where(x => x.TaskId == filter.TaskId);
        if (filter.ReleaseId != null) query = query.Where(x => x.ReleaseId == filter.ReleaseId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.ArtifactId)
            .Skip(offset).Take(filter.PageSize).ToListAsync(ct);
        return (items, total);
    }

    internal Task<PendingFile> StageAsync(ArtifactAccess user, string name, Stream input, CancellationToken ct) =>
        user.Upload ? storage.StageAsync(user.Workspace, clock.GetUtcNow(), name, input, ct)
            : throw ArtifactException.Denied();

    internal async Task<ArtifactFile> CommitAsync(ArtifactAccess user, PendingFile pending, ArtifactMetadata info,
        CancellationToken ct, string? assignmentId = null)
    {
        var channel = info.Channel ?? "build";
        var apk = pending.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase);
        var platform = info.Platform ?? (apk ? "android" : "other");
        if (!user.Upload || (channel == "release" && !user.Publish)) throw ArtifactException.Denied();
        if (channel is not ("build" or "prerelease" or "release") ||
            platform is not ("android" or "windows" or "macos" or "ios" or "web" or "report" or "other") ||
            info.Version?.Length > 128 || info.CommitSha is { } sha &&
                (sha.Length is < 7 or > 64 || !sha.All(char.IsAsciiHexDigit)) ||
            info.ExpiresAtUtc <= clock.GetUtcNow())
            throw ArtifactException.Invalid("请检查平台、发布渠道、版本、提交编号和有效期。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (assignmentId != null)
            await RequireAssignmentAsync(user.Workspace, user.Actor, info.TaskId!, assignmentId, ct);
        else if (info.TaskId != null && !await db.WorkspaceTasks.AnyAsync(
            t => t.WorkspaceId == user.Workspace && t.TaskId == info.TaskId, ct))
            throw ArtifactException.Missing();

        if (info.ReleaseId != null)
        {
            var release = await ReleaseAsync(user, info.ReleaseId, ct);
            if (release.PublishedAtUtc != null || channel != "build")
                throw ArtifactException.Conflict("只能将构建包加入未发布的版本。");
        }
        var file = new ArtifactFile
        {
            WorkspaceId = user.Workspace, ArtifactId = pending.Id, Name = pending.Name, Channel = channel,
            TaskId = info.TaskId, ReleaseId = info.ReleaseId, Platform = platform, Version = info.Version,
            CommitSha = info.CommitSha, StorageRelPath = pending.Relative, SizeBytes = pending.Size,
            Sha256 = pending.Hash, UploadedBy = user.Actor, CreatedAtUtc = pending.Created,
            ExpiresAtUtc = info.ExpiresAtUtc?.ToUniversalTime(),
            ContentType = apk ? "application/vnd.android.package-archive" : "application/octet-stream"
        };
        db.Add(file);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        pending.Committed = true;
        return file;
    }

    internal async Task RequireAssignmentAsync(string workspace, string agent, string task, string assignment,
        CancellationToken ct)
    {
        var live = await (from t in db.WorkspaceTasks
                          join a in db.TaskAssignmentAttempts on t.ActiveAssignmentId equals a.AttemptId
                          where t.WorkspaceId == workspace && t.TaskId == task &&
                              t.Status == WorkspaceTaskStatus.InProgress && a.WorkspaceId == workspace &&
                              a.TaskId == task && a.AgentId == agent && a.AttemptId == assignment &&
                              a.ReleasedAtUtc == null && a.Status == AssignmentAttemptStatus.InProgress
                          select a).AnyAsync(ct);
        if (!live) throw ArtifactException.Denied();
    }

    internal async Task DeleteAsync(ArtifactAccess user, string id, CancellationToken ct)
    {
        if (!user.Upload) throw ArtifactException.Denied();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await db.Set<ArtifactFile>().SingleOrDefaultAsync(
            x => x.WorkspaceId == user.Workspace && x.ArtifactId == id, ct) ?? throw ArtifactException.Missing();
        if (file.Channel == "release" && !user.Publish) throw ArtifactException.Denied();
        var path = storage.FilePath(file);
        await db.Set<ArtifactShareLink>().Where(x => x.WorkspaceId == user.Workspace && x.ArtifactId == id)
            .ExecuteDeleteAsync(ct);
        db.Remove(file);
        await db.SaveChangesAsync(ct);
        var tombstone = path + ".deleting";
        var exists = File.Exists(path);
        if (exists) File.Move(path, tombstone);
        try { await tx.CommitAsync(ct); }
        catch
        {
            if (exists) File.Move(tombstone, path);
            throw;
        }
        if (exists) File.Delete(tombstone);
    }
}
