using Microsoft.EntityFrameworkCore;
using PuddingChatScope;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Task visibility follows the task board's workspace ACL and exact workspace/task pair.</summary>
public sealed class ScopedChatGrants(IDbContextFactory<PlatformDbContext> factory) : IScopedChatGrants
{
    public async Task<ChatGrant> GetAsync(string workspaceId, string ownerUserId, string? taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var readers = WorkspaceAccessQuery.Users(db, workspaceId, WorkspaceAccessPolicy.ReadOnly);
        var writers = WorkspaceAccessQuery.Users(db, workspaceId, WorkspaceAccessPolicy.Write);
        var access = readers.Where(user => user.UserId == ownerUserId)
            .Select(user => writers.Any(writer => writer.Id == user.Id) ? ChatGrant.Write : ChatGrant.Read);
        if (taskId == null) return await access.SingleOrDefaultAsync(ct);

        // 终态提交后立即只读，不等待后台停稳和清单回收。
        var result = await (from grant in access
            from task in db.WorkspaceTasks
            where task.WorkspaceId == workspaceId && task.TaskId == taskId
            select new { grant, task.Status }).SingleOrDefaultAsync(ct);
        if (result == null) return ChatGrant.None;
        return TaskStateMachine.IsTerminal(result.Status) ? ChatGrant.Read : result.grant;
    }
}
