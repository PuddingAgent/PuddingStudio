using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PuddingExecution.Contracts;

namespace PuddingNode.Control;

/// <summary>One fixed transport per listener. Private keys are read only from operator-provided files.</summary>
public sealed class NodeEndpoint : IDisposable
{
    public IPAddress Address { get; }
    public int Port { get; }
    public TransportMode Mode { get; }
    public string Url => $"{(Mode == TransportMode.Plain ? "http" : "https")}://{Address}:{Port}";
    internal IPNetwork? TrustedNetwork { get; }
    internal X509Certificate2? Server { get; }
    internal X509Certificate2? SigningRoot { get; }

    public NodeEndpoint(string address, int port, string transport = "tls", bool allowPlain = false,
        string? trustedNetwork = null, string? serverPfx = null, string? serverPasswordFile = null,
        string? clientCaPfx = null, string? clientCaPasswordFile = null)
    {
        if (!IPAddress.TryParse(address, out var ip) || PrivatePrefix(ip) == 0)
            throw new ArgumentException("请指定本机内网或回环 IPv4 地址。");
        if (port is < 1 or > 65535 or 8199 or 8200)
            throw new ArgumentOutOfRangeException(nameof(port));
        (Address, Port) = (ip, port);
        Mode = transport.ToLowerInvariant() switch
        {
            "tls" => TransportMode.Tls,
            "mtls" => TransportMode.Mtls,
            "plain" when allowPlain => TransportMode.Plain,
            _ => throw new ArgumentException("请选用 tls 或 mtls。仅在可信网络显式允许明文后才可使用 plain。")
        };
        if (Mode == TransportMode.Plain)
        {
            if (IPAddress.IsLoopback(ip)) trustedNetwork ??= "127.0.0.0/8";
            if (!IPNetwork.TryParse(trustedNetwork, out var network) ||
                PrivatePrefix(network.BaseAddress) is 0 || network.PrefixLength < PrivatePrefix(network.BaseAddress))
                throw new ArgumentException("明文入口必须限定可信来源，请填写内网或回环 IPv4 网段。");
            TrustedNetwork = network;
            return;
        }

        try
        {
            Server = Load(serverPfx, serverPasswordFile, "ServerPfx");
            if (!Server.MatchesHostname(ip.ToString(), allowCommonName: false) ||
                Server.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority))
                throw new ArgumentException("服务端证书必须是包含监听 IP 的终端证书。");
            if (Mode != TransportMode.Mtls) return;

            SigningRoot = Load(clientCaPfx, clientCaPasswordFile, "ClientCaPfx");
            using var key = SigningRoot.GetECDsaPrivateKey();
            if (key?.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP384.Oid.Value ||
                !SigningRoot.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) ||
                !SigningRoot.Extensions.OfType<X509KeyUsageExtension>().Any(e => e.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)) ||
                SigningRoot.NotAfter.ToUniversalTime() <= DateTime.UtcNow + CA.PuddingNodeCA.Lifetime)
                throw new ArgumentException("双向 TLS 需要可签发节点证书的 P-384 根证书。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static int PrivatePrefix(IPAddress address) => address.GetAddressBytes() switch
    {
        [127 or 10, _, _, _] => 8,
        [172, >= 16 and <= 31, _, _] => 12,
        [192, 168, _, _] => 16,
        _ => 0
    };

    private static X509Certificate2 Load(string? path, string? passwordFile, string setting)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"请配置 Execution:DistributedNodes:{setting} 指向含私钥的 PFX 文件。");
        var password = passwordFile == null ? null : File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
        var cert = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        if (cert.HasPrivateKey && cert.NotBefore <= DateTime.Now && DateTime.Now < cert.NotAfter) return cert;
        cert.Dispose();
        throw new ArgumentException("请提供有效期内含私钥的 PFX 证书。");
    }

    public string JoinCommand(byte[] code) =>
        $"echo '{Convert.ToBase64String(code)}' | pudding-noded --transport {Mode.ToString().ToLowerInvariant()} --endpoint {Url} --token-stdin";

    public void Dispose()
    {
        Server?.Dispose();
        SigningRoot?.Dispose();
    }
}
