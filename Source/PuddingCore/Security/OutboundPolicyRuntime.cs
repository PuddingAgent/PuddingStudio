using System.Collections.Frozen;
using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;

namespace PuddingCode.Security;

/// <summary>每个策略实例独立注入，网卡和端口在建连时读取。自定义端口只能追加保护。</summary>
public sealed record OutboundPolicyRuntime
{
    public static readonly FrozenSet<int> ManagementPorts = new[] { 8199, 8200, 10596 }.ToFrozenSet();

    public Func<string, CancellationToken, ValueTask<IPAddress[]>> DnsResolver { get; init; } =
        (host, ct) => new(Dns.GetHostAddressesAsync(host, ct));
    public Func<IReadOnlySet<IPAddress>> LocalUnicastAddresses { get; init; } = () =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).ToHashSet();
    public Func<IReadOnlySet<int>> LocalReservedPorts { get; init; } = () => ManagementPorts;
    /// <summary>仅开发或测试宿主提供当前 Core 的模拟模型端口，默认不豁免。</summary>
    public Func<int?> DevelopmentFakeLlmPort { get; init; } = () => null;
    public Func<IReadOnlyList<(IPAddress Network, int PrefixLength)>> TunIpv6Prefixes { get; init; } =
        ReadTunPrefixes;
    public IReadOnlyList<(IPAddress Network, int PrefixLength)> TrustedProxyCidrs { get; init; } = [];
    public ILogger? Logger { get; init; }

    internal static bool IsManagementPort(int port) => ManagementPorts.Contains(port);

    private static bool IsTunName(string name)
    {
        var index = name.StartsWith("utun", StringComparison.OrdinalIgnoreCase) ? 4
            : name.StartsWith("tun", StringComparison.OrdinalIgnoreCase) ? 3 : -1;
        return index >= 0 && !name.AsSpan(index).ContainsAnyExceptInRange('0', '9');
    }

    private static IReadOnlyList<(IPAddress Network, int PrefixLength)> ReadTunPrefixes()
    {
        // Windows 上 Wintun 也可能报告为以太网适配器，不能把普通局域网 ULA 当成虚拟地址。
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                (n.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                 n.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                 n.Description.Contains("TUN Adapter", StringComparison.OrdinalIgnoreCase) ||
                 IsTunName(n.Name)))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.IsIPv6UniqueLocal && a.PrefixLength is >= 7 and <= 128)
            .Select(a => (a.Address, a.PrefixLength)).ToArray();
    }
}
