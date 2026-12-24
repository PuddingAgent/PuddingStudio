using System.Net;
using System.Net.Sockets;

namespace PuddingMcpServer.Contracts;

/// <summary>Server options. BindAddress is fixed to the IPv4 loopback address; non-loopback values fail validation.</summary>
public sealed class McpServerOptions
{
    public const string LoopbackBindAddress = "127.0.0.1";

    /// <summary>Fixed default port so external clients keep the same URL across restarts.</summary>
    public const int DefaultPort = 10596;

    public string BindAddress { get; set; } = LoopbackBindAddress;

    /// <summary>TCP port to listen on. 0 lets the OS pick an ephemeral port (useful for tests).</summary>
    public int Port { get; set; } = DefaultPort;

    public string McpPath { get; set; } = "/mcp";

    public string LocalHubBasePath { get; set; } = "/api/local-hub/v1";

    public string ServerName { get; set; } = "pudding-mcp-server";

    public string ServerVersion { get; set; } = "1.0.0";

    public string ProtocolVersion { get; set; } = "2025-06-18";

    public string[] SupportedProtocolVersions { get; set; } = ["2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>Interval for automatic notifications/progress heartbeats during a long tool call. Zero disables it.</summary>
    public TimeSpan ProgressHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromHours(2);

    public int MaxRequestBodyBytes { get; set; } = 1_048_576;

    public void Validate()
    {
        if (!IPAddress.TryParse(BindAddress, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            !address.Equals(IPAddress.Loopback))
        {
            throw new ArgumentException(
                $"McpServerOptions.BindAddress must be the IPv4 loopback address {LoopbackBindAddress}.",
                nameof(BindAddress));
        }

        if (Port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port), "Port must be between 0 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(McpPath) || !McpPath.StartsWith('/'))
        {
            throw new ArgumentException("McpPath must start with '/'.", nameof(McpPath));
        }

        if (string.IsNullOrWhiteSpace(LocalHubBasePath) || !LocalHubBasePath.StartsWith('/'))
        {
            throw new ArgumentException("LocalHubBasePath must start with '/'.", nameof(LocalHubBasePath));
        }

        if (MaxRequestBodyBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRequestBodyBytes));
        }
    }
}
