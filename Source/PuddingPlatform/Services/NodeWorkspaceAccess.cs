using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public sealed class NodeWorkspaceAccess(ITaskAssignmentQueries db)
{
    public Task<bool> IsMemberAsync(string workspaceId, string actor, CancellationToken ct) =>
        db.WorkspaceMembers.AnyAsync(m => m.User.UserId == actor && m.User.IsEnabled
                && m.Workspace.WorkspaceId == workspaceId && m.Workspace.IsEnabled
                && m.AccessLevel >= WorkspaceAccessPolicy.ReadOnly, ct);

    public async Task<bool> IsAdminAsync(string workspaceId, string actor, CancellationToken ct) =>
        await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, actor, WorkspaceAccessPolicy.ReadOnly, ct) == UserType.Admin;

    public async Task<string?> FindTaskAgentAsync(string workspaceId, string taskId, CancellationToken ct)
    {
        var task = await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(
            t => t.WorkspaceId == workspaceId && t.TaskId == taskId, ct);
        if (task == null) return null;
        var agent = task.ActiveAssignmentId == null ? task.PreferredAgentId :
            await db.TaskAssignmentAttempts.Where(a => a.WorkspaceId == workspaceId && a.TaskId == taskId &&
                a.AttemptId == task.ActiveAssignmentId).Select(a => a.AgentId).SingleOrDefaultAsync(ct);
        return agent ?? "unassigned:" + taskId;
    }
}
