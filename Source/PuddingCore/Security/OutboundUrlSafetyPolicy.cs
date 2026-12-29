using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using PuddingCode.Diagnostics;

namespace PuddingCode.Security;

/// <summary>按用途校验 URL 与实际 TCP 落点。代理只解析代理自身，直连只使用本次校验的地址。</summary>
public sealed class OutboundUrlSafetyPolicy
{
    private sealed record Profile(string Name, bool HttpsOnly = false, bool AllowProxy = false,
        bool AllowTunFakeIp = false, bool AllowLan = false, bool AllowLoopback = false,
        bool AllowTrustedExit = false);

    public static readonly OutboundUrlSafetyPolicy Public = new(new("public"));
    // 外部提供的图片链接只直连公网，不继承模型或技能下载的代理与 TUN 权限。
    public static readonly OutboundUrlSafetyPolicy PublicHttps = new(new("public_https", HttpsOnly: true));
    public static readonly OutboundUrlSafetyPolicy ModelApiPublic = new(new("model_api_public",
        HttpsOnly: true, AllowProxy: true, AllowTunFakeIp: true, AllowTrustedExit: true));
    public static readonly OutboundUrlSafetyPolicy ModelApiPrivate = new(new("model_api_private", AllowLan: true));
    public static readonly OutboundUrlSafetyPolicy ModelApiLocal = new(new("model_api_local",
        AllowLan: true, AllowLoopback: true));
    public static readonly OutboundUrlSafetyPolicy SkillDownload = new(new("skill_download",
        HttpsOnly: true, AllowProxy: true, AllowTunFakeIp: true));
    public static readonly OutboundUrlSafetyPolicy HomeAssistant = new(new("home_assistant", AllowLan: true));
    // 宿主的现有 DirectLlm 与余额查询入口共用公网模型档案。
    public static readonly OutboundUrlSafetyPolicy ModelApi = ModelApiPublic;

    private readonly Profile _profile;
    private readonly OutboundPolicyRuntime _runtime;
    public string PolicyName => _profile.Name;

    private OutboundUrlSafetyPolicy(Profile profile, OutboundPolicyRuntime? runtime = null)
        => (_profile, _runtime) = (profile, runtime ?? new());

    public OutboundUrlSafetyPolicy WithRuntime(OutboundPolicyRuntime runtime) => new(_profile, runtime);

    public bool Allows(Uri? uri) => UrlRule(uri) is null;

    public Uri Require(string? url)
    {
        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        if (UrlRule(uri) is { } rule)
        {
            var error = Block(rule, "url_preflight", uri);
            throw new InvalidOperationException(error.Message, error);
        }
        return uri!;
    }

    public bool AllowsAddress(IPAddress address) =>
        AddressRule(Normalize(address), null, _runtime.LocalUnicastAddresses(), literal: true) is null;

    private string? UrlRule(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https" or "http" } ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return "invalid_scheme";
        if (uri.UserInfo.Length != 0) return "userinfo_forbidden";
        if (uri.Port <= 0) return "invalid_port";
        var host = uri.IdnHost.TrimEnd('.');
        if (host.Length == 0) return "invalid_scheme";
        if (IsMetadataHost(host)) return "cloud_metadata_blocked";
        if (IPAddress.TryParse(host, out var ip))
        {
            if (AddressRule(Normalize(ip), uri, _runtime.LocalUnicastAddresses(), literal: true) is { } rule)
                return rule;
        }
        else if (IsLocalhost(host))
        {
            if (ReservedLocalTarget(uri)) return "reserved_management_port";
            if (!_profile.AllowLoopback) return "loopback_blocked";
        }
        if (OutboundPolicyRuntime.IsManagementPort(uri.Port)) return "reserved_management_port";
        return _profile.HttpsOnly && uri.Scheme != "https" ? "https_required" : null;
    }

    private static bool IsMetadataHost(string host) => host.ToLowerInvariant() is
        "metadata.google.internal" or "metadata.goog" or "instance-data" or "metadata.tencentyun.com";

    private static bool IsLocalhost(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static IPAddress Normalize(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
        // 作用域 ID 不应改变元数据或网卡地址的比较结果。
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0
            ? new IPAddress(ip.GetAddressBytes()) : ip;
    }

    private static readonly HashSet<IPAddress> Metadata =
    [
        IPAddress.Parse("169.254.169.254"), IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("100.100.100.200"), IPAddress.Parse("fd00:ec2::254")
    ];

    private static string? PermanentRule(IPAddress ip)
    {
        if (Metadata.Contains(ip)) return "cloud_metadata_blocked";
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6UniqueLocal) return null;
            // 仅全球单播，排除隧道、文档及特殊用途段。
            return (bytes[0] & 0xe0) != 0x20 || bytes[0] == 0x20 &&
                (bytes[1] == 2 || bytes[1] == 1 && (bytes[2] == 0 || bytes[2] == 13 && bytes[3] == 184))
                ? "link_local_blocked" : null;
        }
        return bytes is [0 or >= 224, ..] or [169, 254, ..] or [192, 0, ..]
            or [198, 51, 100, _] or [203, 0, 113, _] ? "link_local_blocked" : null;
    }

    private static bool IsPrivate(IPAddress ip) => ip.IsIPv6UniqueLocal || ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [100, >= 64 and <= 127, _, _];

    private static bool InPrefixes(IPAddress ip, IReadOnlyList<(IPAddress Network, int PrefixLength)> prefixes)
        => prefixes.Any(p => p.Network.AddressFamily == ip.AddressFamily &&
            new IPNetwork(p.Network, p.PrefixLength).Contains(ip));

    private static bool IsFake(IPAddress ip, IReadOnlyList<(IPAddress Network, int PrefixLength)> tun) =>
        ip.GetAddressBytes() is [198, 18 or 19, _, _] || ip.IsIPv6UniqueLocal && InPrefixes(ip, tun);

    private bool ReservedLocalTarget(Uri target)
    {
        if (OutboundPolicyRuntime.IsManagementPort(target.Port)) return true;
        if (!_runtime.LocalReservedPorts().Contains(target.Port)) return false;
        // 只为开发环境内置的模拟模型保留精确路径。预检和实际连接均检查，代理永远不豁免。
        return !(_profile.AllowLoopback && target.IsLoopback &&
            target.AbsolutePath is "/__fake_llm/v1" or "/__fake_llm/v1/" or "/__fake_llm/v1/chat/completions" &&
            _runtime.DevelopmentFakeLlmPort() == target.Port);
    }

    private string? AddressRule(IPAddress ip, Uri? target, IReadOnlySet<IPAddress> local, bool literal)
    {
        if (PermanentRule(ip) is { } rule) return rule;
        var loopback = IPAddress.IsLoopback(ip);
        if (loopback || local.Contains(ip))
        {
            if (target is not null && ReservedLocalTarget(target))
                return "reserved_management_port";
            if (!loopback) return "local_nic_blocked";
            return _profile.AllowLoopback ? null : "loopback_blocked";
        }
        if (literal && IsFake(ip, ip.IsIPv6UniqueLocal ? _runtime.TunIpv6Prefixes() : []))
            return "fake_ip_literal_blocked";
        return !_profile.AllowLan && IsPrivate(ip) ? "private_network_blocked" : null;
    }

    private static string ProxyPath(Uri proxy) =>
        proxy.IsAbsoluteUri && proxy.Scheme.StartsWith("socks", StringComparison.Ordinal) ? "socks_proxy" : "http_proxy";

    private void CheckProxy(Uri target, Uri proxy)
    {
        if (proxy is not { IsAbsoluteUri: true, Scheme: "http" or "https" or "socks4" or "socks4a" or "socks5" }
            || proxy.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || proxy.Port <= 0 || proxy.IdnHost.Length == 0 || IsMetadataHost(proxy.IdnHost.TrimEnd('.'))
            || OutboundPolicyRuntime.IsManagementPort(proxy.Port)
            || IsLocalhost(proxy.IdnHost.TrimEnd('.')) && _runtime.LocalReservedPorts().Contains(proxy.Port))
            throw Block("proxy_endpoint_blocked", ProxyPath(proxy), target, proxy);

        if (IPAddress.TryParse(proxy.IdnHost.TrimEnd('.'), out var literal))
            CheckProxyAddresses(target, proxy, [Normalize(literal)]);
    }

    private void CheckProxyAddresses(Uri target, Uri proxy, IPAddress[] addresses)
    {
        // 允许回环和内网代理，但端点本身永远不能指向管理面、元数据或虚拟 IP。
        var tun = addresses.Any(a => a.IsIPv6UniqueLocal) ? _runtime.TunIpv6Prefixes() : [];
        var local = _runtime.LocalReservedPorts().Contains(proxy.Port) ? _runtime.LocalUnicastAddresses() : null;
        if (addresses.Any(ip => PermanentRule(ip) != null || IsFake(ip, tun) ||
                local != null && (IPAddress.IsLoopback(ip) || local.Contains(ip))))
            throw Block("proxy_endpoint_blocked", ProxyPath(proxy), target, proxy, addresses);
    }

    /// <summary>返回允许建连的实际 IP。显式代理路径只解析代理，直连按整组答案判定。</summary>
    public async ValueTask<(string RoutingPath, IPAddress[] Addresses)> ResolveConnectionAsync(
        Uri target, Uri? proxy = null, CancellationToken ct = default)
    {
        if (UrlRule(target) is { } rule) throw Block(rule, "url_preflight", target);
        if (!_profile.AllowProxy) proxy = null;
        if (proxy != null) CheckProxy(target, proxy);
        var path = proxy == null ? "direct" : ProxyPath(proxy);
        var host = (proxy ?? target).IdnHost;
        // 字面地址已通过 URL 或代理校验，无需再次读取网卡或 DNS。
        if (IPAddress.TryParse(host.TrimEnd('.'), out var literal)) return (path, [Normalize(literal)]);
        var addresses = (await _runtime.DnsResolver(host, ct)).Select(Normalize).ToArray();
        if (addresses.Length == 0) throw Block("dns_empty", path, target, proxy);
        if (proxy != null)
        {
            CheckProxyAddresses(target, proxy, addresses);
            return (path, addresses);
        }

        var local = _runtime.LocalUnicastAddresses();
        var tun = addresses.Any(a => a.IsIPv6UniqueLocal) ? _runtime.TunIpv6Prefixes() : [];
        var fakeCount = addresses.Count(ip => IsFake(ip, tun));
        var httpsDomain = target.Scheme == "https" && target.HostNameType == UriHostNameType.Dns;
        if (fakeCount != 0)
        {
            path = "tun_fake_ip";
            if (fakeCount != addresses.Length)
                throw Block("fake_ip_not_allowed", path, target, addresses: addresses);
            // IPv6 元数据即使位于活跃 TUN 的 ULA 前缀内也不得放行。
            if (addresses.Any(Metadata.Contains))
                throw Block("cloud_metadata_blocked", path, target, addresses: addresses);
            if (addresses.Any(local.Contains))
                throw Block("local_nic_blocked", path, target, addresses: addresses);
            if (!_profile.AllowTunFakeIp || !httpsDomain)
                throw Block("fake_ip_not_allowed", path, target, addresses: addresses);
            return (path, addresses);
        }

        // 公网出口与普通公网直连不可区分。仅在命中显式授权的内网出口时标注代理路径。
        foreach (var ip in addresses)
        {
            var denied = AddressRule(ip, target, local, literal: false);
            if (denied == "private_network_blocked" && _profile.AllowTrustedExit &&
                httpsDomain && InPrefixes(ip, _runtime.TrustedProxyCidrs))
            {
                path = "proxy_exit_ip";
                continue;
            }
            if (denied != null) throw Block(denied, path, target, addresses: addresses);
        }
        return (path, addresses);
    }

    private OutboundAddressBlockedException Block(string rule, string path, Uri? target, Uri? proxy = null,
        IPAddress[]? addresses = null)
    {
        var error = new OutboundAddressBlockedException(rule, path, PolicyName, target, proxy, addresses);
        _runtime.Logger?.LogWarning(
            "[OutboundPolicy] BLOCKED policy={Policy} path={Path} rule={Rule} host={Host} port={Port} ips={Ips} proxy={Proxy}",
            PolicyName, path, rule, error.TargetHost, error.TargetPort,
            string.Join(",", error.ResolvedAddresses), error.ProxyEndpoint);
        return error;
    }

    private static Uri? ProxyFor(IWebProxy? proxy, Uri destination)
    {
        if (proxy is null || proxy.IsBypassed(destination)) return null;
        var route = proxy.GetProxy(destination);
        return route == destination ? null : route;
    }

    public HttpMessageHandler CreateHandler(SocketsHttpHandler? transport = null)
    {
        transport ??= new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        transport.AllowAutoRedirect = false;
        transport.UseCookies = false;
        transport.SslOptions.RemoteCertificateValidationCallback = null;
        transport.UseProxy &= _profile.AllowProxy;
        if (transport.UseProxy) transport.Proxy ??= HttpClient.DefaultProxy;
        var proxy = transport.UseProxy ? transport.Proxy : null;
        transport.ConnectCallback = (context, ct) => ConnectAsync(context, proxy, ct);
        return new RequestGuard(this, transport, proxy);
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, IWebProxy? proxy,
        CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var request = context.InitialRequestMessage;
        var target = request.RequestUri!;
        var tunnel = request.Method == HttpMethod.Connect;
        // HTTP(S) 代理的内部 CONNECT 以代理为 RequestUri，Host 才是原始目标。SOCKS 使用原始请求。
        if (tunnel && (request.Headers.Host is not { } host ||
                       !Uri.TryCreate("https://" + host, UriKind.Absolute, out target) || !Allows(target)))
            throw Block("proxy_tunnel_mismatch", "http_proxy", null, request.RequestUri);

        var route = ProxyFor(proxy, target);
        if (route is { IsAbsoluteUri: false })
            throw Block("proxy_endpoint_blocked", "http_proxy", target);
        var expected = route ?? target;
        if ((tunnel && (route is null || route.Scheme != request.RequestUri!.Scheme))
            || !expected.IdnHost.Equals(endpoint.Host, StringComparison.OrdinalIgnoreCase)
            || expected.Port != endpoint.Port)
            throw Block("proxy_tunnel_mismatch", route == null ? "http_proxy" : ProxyPath(route), target, route);

        var (_, addresses) = await ResolveConnectionAsync(target, route, ct);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class RequestGuard(OutboundUrlSafetyPolicy policy, HttpMessageHandler transport, IWebProxy? proxy)
        : DelegatingHandler(transport)
    {
        private void Check(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Connect)
                throw policy.Block("caller_connect_forbidden", "url_preflight", uri);
            if (policy.UrlRule(uri) is { } rule)
                throw policy.Block(rule, "url_preflight", uri);
            if (ProxyFor(proxy, uri) is { } route) policy.CheckProxy(uri, route);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request);
            return base.Send(request, ct);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request);
            return base.SendAsync(request, ct);
        }
    }
}
