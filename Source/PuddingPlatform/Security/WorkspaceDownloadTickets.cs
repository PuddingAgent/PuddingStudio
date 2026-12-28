using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingPlatform.Security;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class AcceptDownloadTicketAttribute : Attribute;

public static class WorkspaceDownloadAuthentication
{
    private const string Scheme = "WorkspaceDownload";

    public static AuthenticationBuilder AddWorkspaceDownloadTickets(this AuthenticationBuilder builder)
    {
        builder.Services.AddSingleton<WorkspaceDownloadTickets>();
        builder.Services.AddHttpLoggingInterceptor<HideTicketQuery>();
        return builder.AddScheme<AuthenticationSchemeOptions, DownloadHandler>(Scheme, _ => { });
    }

    // Only the marked GET can switch away from Bearer. A bad ticket must never fall back to a JWT.
    public static string? Forward(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<AcceptDownloadTicketAttribute>() != null &&
        HttpMethods.IsGet(context.Request.Method) && context.Request.Query.ContainsKey("ticket") ? Scheme : null;

    private sealed class HideTicketQuery : IHttpLoggingInterceptor
    {
        public ValueTask OnRequestAsync(HttpLoggingInterceptorContext context)
        {
            if (context.HttpContext.Request.Query.ContainsKey("ticket"))
                context.LoggingFields &= ~HttpLoggingFields.RequestQuery;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnResponseAsync(HttpLoggingInterceptorContext context) => ValueTask.CompletedTask;
    }

    private sealed class DownloadHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder, WorkspaceDownloadTickets tickets, PlatformDbContext db)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var query = Request.Query;
            if (Forward(Context) == null || Request.Headers.ContainsKey(HeaderNames.Authorization) ||
                query.Count != 1 || query["ticket"].Count != 1 ||
                Request.RouteValues["workspaceId"] is not string workspace ||
                tickets.Redeem(Context, workspace, query["ticket"][0]) is not { } grant ||
                !await db.AppUsers.AsNoTracking().AnyAsync(u => u.UserId == grant.Actor && u.IsEnabled &&
                    u.TokenVersion == grant.Version, Context.RequestAborted))
                return AuthenticateResult.Fail("下载链接已失效，请重新获取");

            Context.Features.Set(grant);
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, grant.Actor)], Scheme.Name);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
        }
    }
}

internal sealed record DownloadGrant(string Actor, string Version, string Workspace, string Path, string? RootId,
    string Disposition, string PathHash, long Length, DateTimeOffset Modified, DateTimeOffset Expires, bool Media)
{
    internal static string HashPath(string fullPath) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
    internal bool Matches(ResolvedDeliverableFile file) => PathHash == HashPath(file.FullPath) &&
        file.Length == Length && file.LastWriteTimeUtc == Modified;
}

// The URL carries only a random handle and a MAC. Claims, paths and the signing key stay in this process.
public sealed class WorkspaceDownloadTickets(TimeProvider? clock = null) : IDisposable
{
    internal const int LifetimeSeconds = 60;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 4096 });

    private sealed class Entry(DownloadGrant grant)
    {
        internal readonly DownloadGrant Grant = grant;
        internal int Used;
        internal readonly string Proof = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    }

    private byte[] Sign(string id, DownloadGrant grant) =>
        HMACSHA256.HashData(_key, JsonSerializer.SerializeToUtf8Bytes(new { id, grant }));

    internal string? Issue(string actor, string version, string workspace, string path, string? rootId,
        string disposition, ResolvedDeliverableFile file, bool media)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var grant = new DownloadGrant(actor, version, workspace, path, rootId, disposition,
            DownloadGrant.HashPath(file.FullPath), file.Length, file.LastWriteTimeUtc,
            _clock.GetUtcNow().AddSeconds(LifetimeSeconds), media);
        var entry = new Entry(grant);
        _cache.Set(id, entry, new MemoryCacheEntryOptions
        {
            Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(LifetimeSeconds)
        });
        return _cache.TryGetValue(id, out _) ? id + Convert.ToHexString(Sign(id, grant)) : null;
    }

    internal DownloadGrant? Redeem(HttpContext context, string workspace, string? token)
    {
        if (token is not { Length: 96 } || !token.All(char.IsAsciiHexDigitUpper)) return null;
        var id = token[..32];
        if (!_cache.TryGetValue<Entry>(id, out var entry) || entry == null) return null;
        var grant = entry.Grant;
        var remaining = grant.Expires - _clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero || grant.Workspace != workspace ||
            !CryptographicOperations.FixedTimeEquals(Sign(id, grant), Convert.FromHexString(token.AsSpan(32))))
            return null;

        // One initial redemption. Subsequent seeks require a single byte range AND the first browser's
        // short-lived HttpOnly proof. Copying the URL cannot replay the download or start another player.
        var cookie = "PuddingRange-" + id;
        if (Interlocked.Exchange(ref entry.Used, 1) != 0)
        {
            if (!grant.Media || !RangeHeaderValue.TryParse(context.Request.Headers.Range.ToString(), out var range) ||
                !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1 ||
                !context.Request.Cookies.TryGetValue(cookie, out var proof) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entry.Proof), Encoding.UTF8.GetBytes(proof)))
                return null;
        }
        else if (grant.Media)
        {
            context.Response.Cookies.Append(cookie, entry.Proof, new CookieOptions
            {
                HttpOnly = true, SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict,
                Secure = context.Request.IsHttps, Path = context.Request.PathBase + context.Request.Path,
                MaxAge = remaining
            });
        }
        else _cache.Remove(id);
        return grant;
    }

    public void Dispose() => _cache.Dispose();
}
