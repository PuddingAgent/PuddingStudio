using System.Globalization;
using System.Net;

namespace PuddingMcpServer;

/// <summary>Host / Origin validation preventing DNS rebinding and cross-site browser access to the loopback port.</summary>
public static class McpHostGuard
{
    public static bool IsAllowedHost(string? hostHeader, IPAddress? localAddress = null)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var host = ExtractHostName(hostHeader);
        if (localAddress is null || IPAddress.IsLoopback(localAddress))
            return host is not null && IsLoopbackHostName(host);

        // Only the actual receiving interface is valid on a non-loopback connection.
        return !localAddress.Equals(IPAddress.Any) && host == localAddress.ToString();
    }

    public static bool IsAllowedOrigin(string? originHeader)
    {
        if (originHeader is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(originHeader))
        {
            return false;
        }

        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsLoopbackHostName(uri.Host);
    }

    private static string? ExtractHostName(string hostHeader)
    {
        var value = hostHeader.Trim();
        if (value.StartsWith('['))
        {
            // IPv6 literals are not accepted; only IPv4 loopback and localhost are allowed.
            return null;
        }

        var colon = value.LastIndexOf(':');
        if (colon >= 0)
        {
            var portText = value[(colon + 1)..];
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port is < 1 or > 65535)
            {
                return null;
            }

            value = value[..colon];
        }

        return value;
    }

    private static bool IsLoopbackHostName(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
}
