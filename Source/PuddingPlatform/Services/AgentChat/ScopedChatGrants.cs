using Microsoft.EntityFrameworkCore;
using PuddingChatScope;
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
        return await readers.Where(user => user.UserId == ownerUserId)
            .Where(_ => taskId == null || db.WorkspaceTasks.Any(
                task => task.WorkspaceId == workspaceId && task.TaskId == taskId))
            .Select(user => writers.Any(writer => writer.Id == user.Id) ? ChatGrant.Write : ChatGrant.Read)
            .SingleOrDefaultAsync(ct);
    }
}
