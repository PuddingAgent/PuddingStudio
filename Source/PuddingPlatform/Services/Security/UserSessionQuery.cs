using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Security;

public static class UserSessionQuery
{
    public static Task<bool> IsCurrentAsync(IServiceProvider services, string userId, string version, string role, CancellationToken ct)
    {
        var db = services.GetRequiredService<PlatformDbContext>();
        return db.AppUsers.AsNoTracking().AnyAsync(u =>
            u.UserId == userId && u.IsEnabled && u.TokenVersion == version &&
            (u.UserType == UserType.Admin) == (role == "admin"), ct);
    }
}
