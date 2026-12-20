using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public static class WorkspaceAccessQuery
{
    public static Task<UserType?> FindUserTypeAsync(PlatformDbContext db, string workspaceId, string userId,
        WorkspaceAccessPolicy minimum, CancellationToken ct) =>
        Users(db, workspaceId, minimum).Where(u => u.UserId == userId)
            .Select(u => (UserType?)u.UserType).SingleOrDefaultAsync(ct);

    internal static IQueryable<AppUserEntity> Users(PlatformDbContext db, string workspaceId, WorkspaceAccessPolicy minimum) =>
         from user in db.AppUsers
         from workspace in db.Workspaces
         where user.IsEnabled && workspace.WorkspaceId == workspaceId && workspace.IsEnabled
         let member = db.WorkspaceMembers.Where(m => m.UserEntityId == user.Id && m.WorkspaceEntityId == workspace.Id)
             .Select(m => (WorkspaceAccessPolicy?)m.AccessLevel).FirstOrDefault()
         let team = db.TeamMembers.Any(m => m.UserEntityId == user.Id && m.TeamEntityId == workspace.TeamEntityId)
         let inherited = team && workspace.TeamAccessPolicy > workspace.CompanyAccessPolicy
             ? workspace.TeamAccessPolicy : workspace.CompanyAccessPolicy
         where user.UserType == UserType.Admin || (member ?? inherited) >= minimum
         select user;
}
