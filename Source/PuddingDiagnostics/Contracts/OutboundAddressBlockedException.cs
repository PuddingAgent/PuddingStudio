using System.Net;

namespace PuddingCode.Diagnostics;

/// <summary>只记录目标主机、端口和代理端点，不持有原始 URI、凭据或请求内容。</summary>
public sealed class OutboundAddressBlockedException : HttpRequestException
{
    public string RuleCode { get; } = "";
    public string RoutingPath { get; } = "";
    public string PolicyName { get; } = "";
    public string? TargetHost { get; }
    public int? TargetPort { get; }
    public string? ProxyEndpoint { get; }
    public IReadOnlyList<string> ResolvedAddresses { get; } = [];
    public string? RemediationHint { get; }

    public OutboundAddressBlockedException(string message) : base(message) { }

    public OutboundAddressBlockedException(string ruleCode, string routingPath, string policyName,
        Uri? target, Uri? proxy = null, IEnumerable<IPAddress>? resolvedAddresses = null)
        : this(ruleCode, routingPath, policyName, target, proxy, resolvedAddresses, Explain(ruleCode))
    {
    }

    private OutboundAddressBlockedException(string ruleCode, string routingPath, string policyName,
        Uri? target, Uri? proxy, IEnumerable<IPAddress>? addresses, (string Reason, string Hint) explanation)
        : base(explanation.Reason + explanation.Hint)
    {
        RuleCode = ruleCode;
        RoutingPath = routingPath;
        PolicyName = policyName;
        RemediationHint = explanation.Hint;
        if (target is { IsAbsoluteUri: true })
        {
            TargetHost = target.IdnHost.TrimEnd('.');
            TargetPort = target.Port;
        }
        if (proxy is { IsAbsoluteUri: true } && proxy.Host.Length > 0)
        {
            var host = proxy.HostNameType == UriHostNameType.IPv6 ? $"[{proxy.IdnHost}]" : proxy.IdnHost;
            ProxyEndpoint = $"{proxy.Scheme}://{host}:{proxy.Port}";
        }
        if (addresses is not null)
            ResolvedAddresses = Array.AsReadOnly(addresses.Take(8).Select(ip => ip.ToString()).ToArray());
    }

    private static (string Reason, string Hint) Explain(string rule) => rule switch
    {
        "https_required" => ("公网模型和技能下载需要加密连接。", "请改用以 https:// 开头的服务地址。"),
        "loopback_blocked" => ("服务地址指向本机回环地址。", "请核对服务域名，使用 Ollama 等本机服务时请选择「本机模型」。"),
        "private_network_blocked" => ("公网服务地址指向内网。", "请检查系统代理，连接内网模型时请选择「局域网服务」。"),
        "local_nic_blocked" => ("服务地址指向当前设备的网卡。", "请检查域名解析和代理设置，改用服务端地址。"),
        "reserved_management_port" => ("服务端口是 Pudding 管理端口。", "请核对服务地址，改用实际的服务端口。"),
        "cloud_metadata_blocked" => ("禁止访问云平台元数据地址。", "请核对服务商提供的地址。"),
        "link_local_blocked" => ("目标属于链路本地或不可用网段。", "请改用可访问的服务地址。"),
        "fake_ip_literal_blocked" => ("不能把代理虚拟 IP 填作服务地址。", "请改填服务的 HTTPS 域名。"),
        "fake_ip_not_allowed" => ("当前请求不支持代理虚拟地址或解析结果混入了其他地址。", "请使用 HTTPS 服务域名并检查代理的 DNS 设置。"),
        "proxy_endpoint_blocked" => ("代理地址不可用或指向受保护的服务。", "请检查系统代理的协议、地址和端口。"),
        "proxy_tunnel_mismatch" => ("代理隧道与配置的地址不一致。", "请核对系统代理和服务域名后重试。"),
        "userinfo_forbidden" => ("服务地址中包含登录信息。", "请移除 @ 和前面的账号密码，单独配置密钥。"),
        "caller_connect_forbidden" => ("应用不能直接建立代理隧道。", "请使用普通的 HTTPS 请求并检查代理设置。"),
        "invalid_port" => ("服务端口无效。", "请填写 1 到 65535 之间的端口。"),
        "invalid_scheme" => ("服务地址格式或协议无效。", "请填写完整的 HTTP 或 HTTPS 地址。"),
        "dns_empty" => ("域名没有解析出可用地址。", "请核对域名并检查 DNS 设置。"),
        _ => ("本机安全策略已拦截服务地址。", "请核对服务地址和代理设置。"),
    };
}
