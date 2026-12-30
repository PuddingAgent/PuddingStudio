using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public static class WorkspaceAccessQuery
{
    // Keep the policy in a single SQL projection. An explicit None is a decision, not a missing grant.
    private sealed class WorkspaceAccessRow
    {
        public required AppUserEntity User { get; init; }
        public required WorkspaceEntity Workspace { get; init; }
        public string? Role { get; init; }
        public WorkspaceAccessPolicy Level { get; init; }
    }

    private static IQueryable<WorkspaceAccessRow> Grants(IWorkspaceAccessQueries db) =>
        from user in db.AppUsers
        from workspace in db.Workspaces
        where user.IsEnabled && (workspace.IsEnabled || user.UserType == UserType.Admin)
        join grant in db.WorkspaceMembers on new { WorkspaceEntityId = workspace.Id, UserEntityId = user.Id }
            equals new { grant.WorkspaceEntityId, grant.UserEntityId } into members
        from member in members.DefaultIfEmpty()
        let team = db.TeamMembers.Any(m => m.UserEntityId == user.Id && m.TeamEntityId == workspace.TeamEntityId)
        // A platform account alone carries no workspace grant. Old company defaults
        // are not proof of membership in the team that owns this workspace.
        let company = workspace.CompanySharingEnabled ? workspace.CompanyAccessPolicy : WorkspaceAccessPolicy.None
        let inherited = team && workspace.TeamAccessPolicy > company ? workspace.TeamAccessPolicy : company
        select new WorkspaceAccessRow
        {
            User = user, Workspace = workspace,
            Role = user.UserType == UserType.Admin ? "manager" : member == null ? null : member.Role,
            Level = user.UserType == UserType.Admin ? WorkspaceAccessPolicy.Manage :
                member == null ? inherited :
                member.AccessLevel == WorkspaceAccessPolicy.None ? WorkspaceAccessPolicy.None :
                member.Role == "" || member.Role == null ? member.AccessLevel :
                member.Role == "manager" ? WorkspaceAccessPolicy.Manage :
                member.Role == "developer" ? WorkspaceAccessPolicy.Write :
                member.Role == "viewer" || member.Role == "reporter" || member.Role == "qa"
                    ? WorkspaceAccessPolicy.ReadOnly : WorkspaceAccessPolicy.None
        };

    public static IQueryable<WorkspaceEntity> FilterAccessibleWorkspaces(IWorkspaceAccessQueries db, string userId,
        WorkspaceAccessPolicy minimum = WorkspaceAccessPolicy.ReadOnly) =>
        Grants(db).Where(g => g.User.UserId == userId && g.Level >= minimum).Select(g => g.Workspace);

    internal static IQueryable<WorkspaceEntity> SessionWorkspaces(IWorkspaceAccessQueries db, string userId) =>
        Grants(db).Where(g => g.User.UserId == userId && g.Level >= WorkspaceAccessPolicy.ReadOnly &&
            g.Role != "reporter" && g.Role != "qa").Select(g => g.Workspace);

    public static async Task<string> GetRoleAsync(IWorkspaceAccessQueries db, string workspaceId, string userId,
        CancellationToken ct = default)
    {
        var row = await Grants(db).Where(g => g.User.UserId == userId && g.Workspace.WorkspaceId == workspaceId)
            .Select(g => new { g.Level, g.Role }).SingleOrDefaultAsync(ct);
        return row == null ? "" : WorkspaceRoles.Resolve(row.Role, row.Level);
    }

    public static Task<WorkspaceAccessPolicy> GetEffectiveAccessAsync(IWorkspaceAccessQueries db, string workspaceId,
        string userId, CancellationToken ct = default) =>
        Grants(db).Where(g => g.User.UserId == userId && g.Workspace.WorkspaceId == workspaceId)
            .Select(g => g.Level).SingleOrDefaultAsync(ct);

    internal static async Task<List<WorkspaceWithPermDto>> ListVisibleAsync(IWorkspaceAccessQueries db, string userId,
        PuddingDataPaths? paths, CancellationToken ct, int? teamId = null, string? workspaceId = null)
    {
        var grants = Grants(db).Where(g => g.User.UserId == userId && g.Level >= WorkspaceAccessPolicy.ReadOnly);
        if (teamId.HasValue) grants = grants.Where(g => g.Workspace.TeamEntityId == teamId.Value);
        if (workspaceId != null) grants = grants.Where(g => g.Workspace.WorkspaceId == workspaceId);
        var rows = await grants.AsNoTracking().OrderBy(g => g.Workspace.Id)
            .Select(g => new
            {
                g.Workspace, g.Workspace.Team.TeamId, TeamName = g.Workspace.Team.Name,
                MemberCount = g.Workspace.Members.Count, g.User.UserType, g.Level, g.Role
            }).ToListAsync(ct);
        return rows.Select(row =>
        {
            var w = row.Workspace;
            return new WorkspaceWithPermDto(w.Id, w.WorkspaceId, w.Slug, row.TeamId, row.TeamName, w.Name,
                w.Description, w.TeamAccessPolicy.ToString(), w.CompanyAccessPolicy.ToString(), w.IsEnabled,
                w.IsFrozen, row.MemberCount, w.CreatedAt, w.UserProfile, w.ProjectBasePath,
                !string.IsNullOrWhiteSpace(w.ProjectBasePath) ? w.ProjectBasePath : paths?.WorkspaceRoot(w.WorkspaceId),
                row.UserType == UserType.Admin ? "Admin" : row.Level.ToString(), w.CompanySharingEnabled,
                WorkspaceRoles.Resolve(row.Role, row.Level));
        }).ToList();
    }

    public static Task<UserType?> FindUserTypeAsync(IWorkspaceAccessQueries db, string workspaceId, string userId,
        WorkspaceAccessPolicy minimum, CancellationToken ct) =>
        Users(db, workspaceId, minimum).Where(u => u.UserId == userId)
            .Select(u => (UserType?)u.UserType).SingleOrDefaultAsync(ct);

    internal static IQueryable<AppUserEntity> Users(IWorkspaceAccessQueries db, string workspaceId, WorkspaceAccessPolicy minimum) =>
        Grants(db).Where(g => g.Workspace.WorkspaceId == workspaceId && g.Workspace.IsEnabled && g.Level >= minimum)
            .Select(g => g.User);
}
