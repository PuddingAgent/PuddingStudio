using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public sealed class AgentFolderConflictException(string message) : Exception(message);

public sealed partial class WorkspaceAgentFileService
{
    private readonly IDbContextFactory<PlatformDbContext>? _folderDatabase;

    private Task<PlatformDbContext> FolderDbAsync(CancellationToken ct) =>
        (_folderDatabase ?? throw new InvalidOperationException("Workspace database unavailable."))
            .CreateDbContextAsync(ct);

    private async Task<string?> GetFolderIdAsync(string workspaceId, string agentId, CancellationToken ct)
    {
        if (_folderDatabase == null) return null;
        await using var db = await FolderDbAsync(ct);
        return await db.AgentFolderMembers.Where(m => m.WorkspaceId == workspaceId && m.AgentId == agentId)
            .Select(m => m.FolderId).SingleOrDefaultAsync(ct);
    }

    public async Task<List<AgentFolder>> ListFoldersAsync(string workspaceId, CancellationToken ct)
    {
        await using var db = await FolderDbAsync(ct);
        return await db.AgentFolders.AsNoTracking().Where(f => f.WorkspaceId == workspaceId)
            .OrderBy(f => f.SortOrder).ThenBy(f => f.Name).ThenBy(f => f.Id).ToListAsync(ct);
    }

    // SQLite acquires the writer lock before the snapshot so simultaneous moves cannot form a cycle.
    public async Task<AgentFolder> SaveFolderAsync(string workspaceId, string? id, string name,
        string? parentId, int sortOrder, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl) || name.Contains('/'))
            throw new ArgumentException("请输入 1 到 80 个字符的目录名，不能包含换行或斜杠。");

        await using var db = await FolderDbAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var all = await db.AgentFolders.Where(f => f.WorkspaceId == workspaceId).ToDictionaryAsync(f => f.Id, ct);
        var folder = id == null ? new AgentFolder { WorkspaceId = workspaceId, Name = name }
            : all.GetValueOrDefault(id) ?? throw new KeyNotFoundException();
        var visited = new HashSet<string> { folder.Id };
        for (var current = parentId; current != null;)
        {
            if (!visited.Add(current))
                throw new AgentFolderConflictException("不能移到本目录或它的子目录中，请选择其他位置。");
            if (!all.TryGetValue(current, out var parent)) throw new KeyNotFoundException();
            current = parent.ParentId;
        }
        if (all.Values.Any(f => f.Id != id && f.ParentId == parentId &&
                f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new AgentFolderConflictException("这里已有同名目录，请换个名称。");

        if (id == null) db.AgentFolders.Add(folder);
        folder.Name = name;
        folder.ParentId = parentId;
        folder.SortOrder = sortOrder;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return folder;
    }

    public async Task DeleteFolderAsync(string workspaceId, string id, CancellationToken ct)
    {
        await using var db = await FolderDbAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var folder = await db.AgentFolders.FindAsync([workspaceId, id], ct) ?? throw new KeyNotFoundException();
        if (await db.AgentFolders.AnyAsync(f => f.WorkspaceId == workspaceId && f.ParentId == id, ct) ||
            await db.AgentFolderMembers.AnyAsync(m => m.WorkspaceId == workspaceId && m.FolderId == id, ct))
            throw new AgentFolderConflictException("目录不为空，请先移出智能体和子目录。");
        db.AgentFolders.Remove(folder);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task MoveAgentAsync(string workspaceId, string agentId, string? folderId, CancellationToken ct)
    {
        // The manifest must remain a resident of this workspace until the membership is saved.
        await _writeLock.WaitAsync(ct);
        try
        {
            if (agentId.StartsWith("crew.", StringComparison.Ordinal) ||
                await FindChatAgentAsync(workspaceId, agentId, ct) is not { IsResident: true })
                throw new KeyNotFoundException();
            await SetMembershipAsync(workspaceId, agentId, folderId, ct);
        }
        finally { _writeLock.Release(); }
    }

    private async Task SetMembershipAsync(string workspaceId, string agentId, string? folderId, CancellationToken ct)
    {
        await using var db = await FolderDbAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var member = await db.AgentFolderMembers.FindAsync([workspaceId, agentId], ct);
        if (folderId == null)
        {
            if (member != null) db.AgentFolderMembers.Remove(member);
        }
        else
        {
            if (!await db.AgentFolders.AnyAsync(f => f.WorkspaceId == workspaceId && f.Id == folderId, ct))
                throw new KeyNotFoundException();
            if (member == null)
                db.AgentFolderMembers.Add(new() { WorkspaceId = workspaceId, AgentId = agentId, FolderId = folderId });
            else
                member.FolderId = folderId;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
