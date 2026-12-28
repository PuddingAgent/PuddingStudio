namespace PuddingMcpServer.Contracts;

/// <summary>Local by default. Listening on all IPv4 interfaces requires an explicit opt-in.</summary>
public sealed class McpServerOptions
{
    public const string LoopbackBindAddress = "127.0.0.1";
    public const string AnyBindAddress = "0.0.0.0";

    public static bool IsSupportedBindAddress(string? value) => value is LoopbackBindAddress or AnyBindAddress;

    /// <summary>Fixed default port so external clients keep the same URL across restarts.</summary>
    public const int DefaultPort = 10596;

    public string BindAddress { get; set; } = LoopbackBindAddress;

    /// <summary>TCP port to listen on. 0 lets the OS pick an ephemeral port (useful for tests).</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>Optional IPv4 CIDRs allowed to reach /mcp when listening on all interfaces.</summary>
    public string[] AllowedCidrs { get; set; } = [];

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
        if (!IsSupportedBindAddress(BindAddress))
        {
            throw new ArgumentException(
                $"McpServerOptions.BindAddress must be {LoopbackBindAddress} or {AnyBindAddress}.",
                nameof(BindAddress));
        }

        if (AllowedCidrs is null || AllowedCidrs.Any(value =>
                !System.Net.IPNetwork.TryParse(value, out var network) ||
                network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
            throw new ArgumentException("AllowedCidrs must contain IPv4 CIDR ranges.", nameof(AllowedCidrs));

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
