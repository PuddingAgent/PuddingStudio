using System.Net;
using Microsoft.AspNetCore.Http;

namespace PuddingPlatform.Services;

/// <summary>
/// Classifies HTTP routes into Internal vs Public/User API surfaces and enforces
/// edge-proxy / non-loopback isolation for internal runtime &amp; control endpoints.
/// <para>
/// Under a <c>CDN → Nginx (HTTPS) → Core (HTTP)</c> topology, internal APIs must never be
/// reachable via reverse-proxied external traffic even if an upstream proxy rule is misconfigured.
/// </para>
/// </summary>
public static class ApiSurfacePolicy
{
    public enum ApiSurfaceKind
    {
        PublicOrUser,
        Internal,
    }

    private static readonly string[] InternalPrefixes =
    [
        "/internal/",
        "/api/runtime",
        "/api/keyvault",
        "/api/native-capability",
        "/api/p2p",
        "/__fake_llm",
        "/admin/reload",
        "/health/subconscious",
        "/gateway/diagnostics",
    ];

    public static ApiSurfaceKind Classify(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
            return ApiSurfaceKind.PublicOrUser;

        foreach (var prefix in InternalPrefixes)
        {
            if (prefix.EndsWith('/'))
            {
                if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return ApiSurfaceKind.Internal;
            }
            else if (value.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || value.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return ApiSurfaceKind.Internal;
            }
        }

        return ApiSurfaceKind.PublicOrUser;
    }

    /// <summary>
    /// Returns true if the request appears to originate externally (either from a non-loopback
    /// remote IP or forwarded through a reverse proxy / CDN via standard forwarding headers).
    /// </summary>
    public static bool IsExternalOrProxiedRequest(HttpContext context)
    {
        if (context.Request.Headers.ContainsKey("X-Forwarded-For")
            || context.Request.Headers.ContainsKey("X-Real-IP")
            || context.Request.Headers.ContainsKey("Forwarded")
            || context.Request.Headers.ContainsKey("CF-Connecting-IP"))
        {
            return true;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null)
            return true;

        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        return !IPAddress.IsLoopback(remoteIp);
    }

    public static bool ShouldBlock(HttpContext context, bool allowExternalInternalApi = false)
    {
        if (allowExternalInternalApi)
            return false;

        return Classify(context.Request.Path) == ApiSurfaceKind.Internal
            && IsExternalOrProxiedRequest(context);
    }
}
