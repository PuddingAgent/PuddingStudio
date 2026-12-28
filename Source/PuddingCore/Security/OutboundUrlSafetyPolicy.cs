using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PuddingCode.Security;

/// <summary>外部地址按用途校验。只有家庭自动化允许连接局域网设备。</summary>
public sealed class OutboundUrlSafetyPolicy
{
    public static readonly OutboundUrlSafetyPolicy Public = new();
    public static readonly OutboundUrlSafetyPolicy SkillDownload = new(httpsOnly: true);
    public static readonly OutboundUrlSafetyPolicy HomeAssistant = new(allowLan: true);

    private readonly bool _httpsOnly;
    private readonly bool _allowLan;

    private OutboundUrlSafetyPolicy(bool httpsOnly = false, bool allowLan = false)
        => (_httpsOnly, _allowLan) = (httpsOnly, allowLan);

    public bool Allows(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true } || uri.UserInfo.Length != 0 ||
            uri.Scheme != "https" && (_httpsOnly || uri.Scheme != "http") ||
            uri.Port is 0 or 8080 or 8199 or 8200 or 10596)
            return false;

        var host = uri.IdnHost.TrimEnd('.');
        return host.Length > 0 && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && (!IPAddress.TryParse(host, out var ip) || AllowsAddress(ip));
    }

    public Uri Require(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Allows(uri))
            throw new InvalidOperationException("目标地址不允许，请检查协议、主机和端口。");
        return uri;
    }

    public bool AllowsAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // 仅全球单播和显式允许的 ULA。排除隧道、文档及云元数据地址。
            if ((bytes[0] & 0xfe) == 0xfc)
                return _allowLan && !address.Equals(IPAddress.Parse("fd00:ec2::254"));
            return (bytes[0] & 0xe0) == 0x20 && !(bytes[0] == 0x20 &&
                (bytes[1] == 2 || bytes[1] == 1 && (bytes[2] == 0 || bytes[2] == 13 && bytes[3] == 184)));
        }

        return bytes[0] switch
        {
            0 or 127 or >= 224 => false,
            10 => _allowLan,
            172 when bytes[1] is >= 16 and <= 31 => _allowLan,
            192 when bytes[1] == 168 => _allowLan,
            100 when bytes[1] is >= 64 and <= 127 => false,
            169 when bytes[1] == 254 => false,
            168 when bytes[1] == 63 && bytes[2] == 129 && bytes[3] == 16 => false,
            192 when bytes[1] == 0 => false,
            198 when bytes[1] is 18 or 19 => false,
            198 when bytes[1] == 51 && bytes[2] == 100 => false,
            203 when bytes[1] == 0 && bytes[2] == 113 => false,
            _ => true
        };
    }

    public HttpMessageHandler CreateHandler(SocketsHttpHandler? transport = null)
    {
        transport ??= new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        transport.AllowAutoRedirect = false;
        transport.UseCookies = false;
        var proxy = transport.UseProxy ? transport.Proxy ?? HttpClient.DefaultProxy : null;
        transport.ConnectCallback = async (context, ct) =>
        {
            var endpoint = context.DnsEndPoint;
            var uri = context.InitialRequestMessage.RequestUri!;
            // 仅保留宿主已配置的系统代理。代理模式下另在每次请求前校验目的地。
            var viaProxy = proxy?.GetProxy(uri) is { } p && p != uri &&
                p.IdnHost.Equals(endpoint.Host, StringComparison.OrdinalIgnoreCase) && p.Port == endpoint.Port;
            var addresses = viaProxy
                ? await Dns.GetHostAddressesAsync(endpoint.Host, ct)
                : await ResolveAsync(endpoint.Host, ct);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // 固定使用本次校验过的地址，避免按域名二次解析。
                await socket.ConnectAsync(addresses, endpoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return new RequestGuard(this, transport, proxy);
    }

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || !addresses.All(AllowsAddress))
            throw new HttpRequestException("禁止连接此目标地址。");

        // 也覆盖绑定在本机网卡上的自定义管理端口。
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
        if (addresses.Any(a => local.Contains(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)))
            throw new HttpRequestException("禁止连接本机服务。");
        return addresses;
    }

    private sealed class RequestGuard(OutboundUrlSafetyPolicy policy, HttpMessageHandler transport, IWebProxy? proxy)
        : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (!policy.Allows(uri))
                throw new HttpRequestException("禁止访问此目标地址。");
            if (proxy is not null && !proxy.IsBypassed(uri))
                await policy.ResolveAsync(uri.IdnHost, ct);
            return await base.SendAsync(request, ct);
        }
    }
}
