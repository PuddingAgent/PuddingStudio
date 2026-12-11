using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public static class WorkspaceAccessQuery
{
    public static Task<UserType?> FindUserTypeAsync(PlatformDbContext db, string workspaceId, string userId,
        WorkspaceAccessPolicy minimum, CancellationToken ct) =>
        (from user in db.AppUsers
         from workspace in db.Workspaces
         where user.UserId == userId && user.IsEnabled && workspace.WorkspaceId == workspaceId && workspace.IsEnabled
         let member = db.WorkspaceMembers.Where(m => m.UserEntityId == user.Id && m.WorkspaceEntityId == workspace.Id)
             .Select(m => (WorkspaceAccessPolicy?)m.AccessLevel).FirstOrDefault()
         let team = db.TeamMembers.Any(m => m.UserEntityId == user.Id && m.TeamEntityId == workspace.TeamEntityId)
         let inherited = team && workspace.TeamAccessPolicy > workspace.CompanyAccessPolicy
             ? workspace.TeamAccessPolicy : workspace.CompanyAccessPolicy
         where user.UserType == UserType.Admin || (member ?? inherited) >= minimum
         select (UserType?)user.UserType).SingleOrDefaultAsync(ct);
}
