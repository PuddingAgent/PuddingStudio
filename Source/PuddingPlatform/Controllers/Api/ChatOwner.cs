using System.Security.Claims;

namespace PuddingPlatform.Controllers.Api;

internal static class ChatOwner
{
    internal static string? Identifier(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier);
    internal static string? Stable(ClaimsPrincipal user) => Identifier(user) ?? user.FindFirstValue("sub");
    internal static string? Legacy(ClaimsPrincipal user) => Identifier(user) ?? user.Identity?.Name;

    internal static string? ForSession(ClaimsPrincipal user, string id) =>
        PuddingChatScope.ScopedSessionKey.IsTaskSession(id) ? Authenticated(user) : Legacy(user);

    // Never combine claims from an unauthenticated or conflicting secondary identity.
    internal static string? Authenticated(ClaimsPrincipal user)
    {
        var ids = user.Identities.Where(i => i.IsAuthenticated).SelectMany(i => i.Claims)
            .Where(c => c.Type is ClaimTypes.NameIdentifier or "sub").Select(c => c.Value)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return ids is [var id] && !string.IsNullOrWhiteSpace(id) ? id : null;
    }
}
