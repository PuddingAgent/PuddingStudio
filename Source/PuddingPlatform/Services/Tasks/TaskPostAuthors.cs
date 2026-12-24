using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingMcpServer.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatform.Services.Tasks;

// Web only. Studio already has the live agent directory. Never project a binding, user entity or
// permission object into a post, or change the stored author kind used by assignment checks.
internal sealed class TaskPostAuthors(IDbContextFactory<PlatformDbContext> factory, ExternalAgentBindingStore? bindings)
{
    public async Task<TaskPost[]> ReadAsync(string workspace, IReadOnlyList<TaskPost> posts,
        string? viewer, bool admin, bool local, CancellationToken ct)
    {
        var users = posts.Where(p => p.AuthorKind == "user").Select(p => p.AuthorId)
            .OfType<string>().Distinct().ToArray();
        var clients = posts.Where(p => p.AuthorKind == "agent" && p.AuthorId?.StartsWith("mcp.", StringComparison.Ordinal) == true)
            .Select(p => p.AuthorId!).Distinct().ToArray();
        if (users.Length == 0 && clients.Length == 0) return posts.ToArray();

        await using var db = await factory.CreateDbContextAsync(ct);
        var people = new Dictionary<string, TaskPostAuthor>();
        if (users.Length > 0)
        {
            var rows = await WorkspaceAccessQuery.Users(db, workspace, WorkspaceAccessPolicy.ReadOnly)
                .Where(u => users.Contains(u.UserId))
                .Select(u => new { u.UserId, u.Username, u.DisplayName, u.Avatar,
                    Role = admin || u.UserId == viewer ? (u.UserType == UserType.Admin ? "管理员" : "普通用户") : null })
                .ToListAsync(ct);
            foreach (var u in rows)
                people[u.UserId] = new(string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName,
                    "active", u.Username, u.Avatar, u.Role);
        }

        var external = new Dictionary<string, TaskPostAuthor>();
        var canManage = clients.Length > 0 && local && viewer != null &&
            await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, viewer, WorkspaceAccessPolicy.Manage, ct) != null;
        foreach (var id in clients)
        {
            if (bindings?.Find(workspace, id) is not { } b) continue;
            var enabled = b.Enabled && b.TokenActive;
            // Match the owner-only, loopback-only visibility of client management.
            var capabilities = canManage && b.ActorId == viewer && enabled
                ? McpPermissionGroups.All.Where(b.AllowedHubPermissions.Contains).ToArray() : null;
            external[id] = new(b.DisplayName, enabled ? "enabled" : "disabled", Capabilities: capabilities);
        }

        var missing = clients.Except(external.Keys).ToArray();
        if (missing.Length > 0)
        {
            var names = await db.TaskMcpAuthors.Where(a => a.WorkspaceId == workspace && missing.Contains(a.AgentId))
                .ToDictionaryAsync(a => a.AgentId, a => a.DisplayName, ct);
            // Older removals may have left a public sender name in the same workspace. Never fetch message bodies.
            var older = missing.Except(names.Keys).ToArray();
            if (older.Length > 0)
            {
                var senders = await db.RoomMessages.Where(m => m.WorkspaceId == workspace &&
                        m.RoomId == LocalHubBackend.Room && m.FromKind == MessageEndpointKinds.ExternalAgent &&
                        older.Contains(m.FromId) && m.FromDisplayName != null && m.FromDisplayName != "")
                    .GroupBy(m => m.FromId)
                    .Select(g => new { Id = g.Key, Name = g.OrderByDescending(m => m.Id).First().FromDisplayName })
                    .ToListAsync(ct);
                foreach (var sender in senders) names[sender.Id] = sender.Name!;
            }
            foreach (var id in missing) external[id] = new(names.GetValueOrDefault(id), "deleted");
        }

        return posts.Select(p => p switch
        {
            { AuthorKind: "user", AuthorId: { } id } =>
                p with { Author = people.GetValueOrDefault(id) ?? new(null, "unavailable") },
            { AuthorKind: "agent", AuthorId: { } id } when external.TryGetValue(id, out var client) =>
                p with { AuthorKind = "mcp", Author = client },
            _ => p
        }).ToArray();
    }
}
