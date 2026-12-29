using System.Security.Cryptography.X509Certificates;

namespace PuddingExecution.Contracts;

/// <summary>由控制面配置监听方式。Plain 和单向 TLS 使用 Bearer，只有 mTLS 要求节点证书。</summary>
public enum TransportMode { Plain = 0, Tls, Mtls }

/// <summary>认证后仅保留凭据摘要或证书指纹，不持有原始令牌或对端证书。</summary>
public abstract record NodeIdentity(NodeId Id);
public sealed record TokenIdentity(NodeId Id, string TokenDigest, TransportMode Mode) : NodeIdentity(Id);
public sealed record CertificateIdentity(NodeId Id, string Fingerprint, string Serial, DateTimeOffset ExpiresAt)
    : NodeIdentity(Id);

/// <summary>传输层提供实际连接方式及凭据。Broker 在安装连接和派发前再次检查吊销状态。</summary>
public interface INodeAuthenticator
{
    event Action? RevocationsChanged;
    TokenIdentity AuthenticateToken(ReadOnlySpan<byte> token, TransportMode transport);
    CertificateIdentity Authenticate(X509Certificate2 peer);
    /// <summary>仅复核已认证身份的有效期和吊销状态，不可代替首次认证。</summary>
    bool IsValid(NodeIdentity identity, DateTimeOffset now);
}
