using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PuddingExecution.Contracts;

namespace PuddingNode.CA;

/// <summary>节点侧只上传签名请求。密钥由调用方持有，便于对接系统密钥容器。</summary>
public static class NodeCertificates
{
    internal const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";

    public static ECDsa CreateKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] CreateCsr(ECDsa key) =>
        new CertificateRequest("CN=pending", key, HashAlgorithmName.SHA256).CreateSigningRequest();

    public static string Pin(X509Certificate2 root) =>
        "sha256:" + root.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();

    /// <summary>用于 join 的 TLS 证书回调，在发送配对码前同时检查 --ca-pin、服务端用途和主机名。</summary>
    public static bool VerifyServer(X509Certificate2 server, string host, X509Certificate2 root,
        string caPin, DateTimeOffset now) =>
        string.Equals(Pin(root), caPin, StringComparison.OrdinalIgnoreCase)
        && server.MatchesHostname(host, allowCommonName: false)
        && ChainsTo(server, root, ServerAuth, now);

    internal static bool ChainsTo(X509Certificate2 certificate, X509Certificate2 root, string usage, DateTimeOffset now)
    {
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(root);
        policy.ApplicationPolicy.Add(new Oid(usage));
        policy.RevocationMode = X509RevocationMode.NoCheck; // 私有根的吊销由本地注册表强制执行
        policy.DisableCertificateDownloads = true;
        policy.VerificationTime = now.UtcDateTime;
        return chain.Build(certificate) && chain.ChainElements.Count == 2
            && chain.ChainElements[^1].Certificate.RawDataMemory.Span.SequenceEqual(root.RawDataMemory.Span);
    }

    internal static X509Extension IdentityExtension(NodeId node)
    {
        var builder = new SubjectAlternativeNameBuilder();
        builder.AddUri(new Uri($"spiffe://pudding.studio/node/{node}"));
        return builder.Build();
    }
}
