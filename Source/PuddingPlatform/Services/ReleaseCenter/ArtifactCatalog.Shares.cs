using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.ReleaseCenter;

public sealed record CreateArtifactShare(DateTimeOffset? ExpiresAtUtc = null, int? MaxDownloads = null);

public sealed partial class ArtifactCatalog
{
    private static string TokenHash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal async Task<(ArtifactShareLink Link, string Token)> ShareAsync(ArtifactAccess user, string id,
        CreateArtifactShare input, CancellationToken ct)
    {
        if (!user.Publish) throw ArtifactException.Denied();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await GetAsync(user, id, ct);
        var now = clock.GetUtcNow();
        var until = input.ExpiresAtUtc?.ToUniversalTime() ?? now.AddDays(1);
        if (file.ExpiresAtUtc < until) until = file.ExpiresAtUtc.Value;
        if (until <= now || input.MaxDownloads is <= 0)
            throw ArtifactException.Invalid("请设置未来的到期时间和正数下载次数。");
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var link = new ArtifactShareLink
        {
            WorkspaceId = user.Workspace, ArtifactId = id, ShareId = Guid.NewGuid().ToString("N"),
            TokenHash = TokenHash(token), MaxDownloads = input.MaxDownloads, CreatedBy = user.Actor,
            ExpiresAtUtc = until
        };
        db.Add(link);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (link, token);
    }

    internal async Task RevokeAsync(ArtifactAccess user, string id, string share, CancellationToken ct)
    {
        if (!user.Publish) throw ArtifactException.Denied();
        var now = clock.GetUtcNow();
        if (await db.Set<ArtifactShareLink>().Where(x => x.WorkspaceId == user.Workspace && x.ArtifactId == id &&
            x.ShareId == share && x.RevokedAtUtc == null).ExecuteUpdateAsync(
                update => update.SetProperty(x => x.RevokedAtUtc, now), ct) == 0)
            throw ArtifactException.Missing();
    }

    internal async Task<(ArtifactFile File, Stream Body)> RedeemAsync(string share, string? token, CancellationToken ct)
    {
        if (token?.Length != 43) throw ArtifactException.Missing();
        var hash = TokenHash(token);
        var now = clock.GetUtcNow();
        var valid = db.Set<ArtifactShareLink>().Where(x => x.ShareId == share && x.TokenHash == hash &&
            x.RevokedAtUtc == null && x.ExpiresAtUtc > now &&
            (x.MaxDownloads == null || x.DownloadCount < x.MaxDownloads));
        var file = await (from link in valid
                          join f in db.Set<ArtifactFile>() on new { link.WorkspaceId, link.ArtifactId }
                              equals new { f.WorkspaceId, f.ArtifactId }
                          where f.ExpiresAtUtc == null || f.ExpiresAtUtc > now
                          select f).AsNoTracking().SingleOrDefaultAsync(ct) ?? throw ArtifactException.Missing();
        var body = storage.Open(file);
        try
        {
            // Recheck the limit and revocation in the same UPDATE that reserves the GET.
            now = clock.GetUtcNow();
            if (await valid.ExecuteUpdateAsync(
                update => update.SetProperty(x => x.DownloadCount, x => x.DownloadCount + 1), ct) == 0)
                throw ArtifactException.Missing();
            return (file, body);
        }
        catch
        {
            await body.DisposeAsync();
            throw;
        }
    }
}
