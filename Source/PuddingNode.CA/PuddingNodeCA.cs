using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PuddingExecution.Contracts;

namespace PuddingNode.CA;

public sealed record PairingCode(byte[] Token, string CaPin, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"配对码 [已隐藏]，有效期至 {ExpiresAt:O}";
}

/// <summary>一次性注册结果。只向节点返回对应的凭据，控制面不可保存整个结果。</summary>
public sealed record NodeEnrollment(NodeId Id, NodePolicy Policy, string HardwareFingerprint,
    X509Certificate2? Certificate, byte[] NodeToken);

/// <summary>每个监听入口固定一种模式。默认只签发令牌，只有 mTLS 需要注入调用方管理的签名根。
/// registeredTokens 仅从控制面受信任的登记表恢复，不能取自节点上报。</summary>
public sealed class PuddingNodeCA(RevokedNodeRegistry registry, TimeProvider clock,
    TransportMode mode = TransportMode.Plain, X509Certificate2? root = null,
    IEnumerable<TokenIdentity>? registeredTokens = null) : INodeAuthenticator
{
    private sealed record Invitation(NodePolicy Policy, DateTimeOffset ExpiresAt);
    private readonly Dictionary<string, Invitation> _pending = [];
    private readonly Dictionary<string, TokenIdentity> _tokens = (registeredTokens ?? [])
        .ToDictionary(t => t.TokenDigest, StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    public TransportMode Mode { get; } = (mode, root) switch
    {
        (TransportMode.Plain or TransportMode.Tls, null) => mode,
        (TransportMode.Mtls, not null) => mode,
        _ => throw new ArgumentException("传输模式与签名根不匹配")
    };
    public RevokedNodeRegistry Revocations => registry;
    public event Action? RevocationsChanged
    {
        add => registry.Changed += value;
        remove => registry.Changed -= value;
    }
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public PuddingNodeCA(X509Certificate2 root, RevokedNodeRegistry registry, TimeProvider clock)
        : this(registry, clock, TransportMode.Mtls, root) { }

    public static X509Certificate2 CreateRoot(ECDsa signingKey, DateTimeOffset now)
    {
        if (signingKey.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP384.Oid.Value)
            throw new CryptographicException("根证书要求 P-384");
        var request = new CertificateRequest("CN=Pudding Node Root", signingKey, HashAlgorithmName.SHA384);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(now.AddMinutes(-1), now.AddYears(10));
    }

    public PairingCode Invite(NodePolicy policy)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in _pending.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToArray())
                _pending.Remove(key);
            var code = new PairingCode(RandomNumberGenerator.GetBytes(32),
                root is null ? string.Empty : NodeCertificates.Pin(root), now.AddMinutes(15));
            _pending.Add(TokenDigest(code.Token), new(policy, code.ExpiresAt));
            return code;
        }
    }

    public NodeEnrollment Enroll(ReadOnlySpan<byte> token, ReadOnlySpan<byte> csr, string hardwareFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardwareFingerprint);
        if (Mode == TransportMode.Mtls ? csr.IsEmpty : !csr.IsEmpty)
            throw new ArgumentException("仅双向 TLS 配对需要证书签名请求", nameof(csr));
        lock (_gate)
        {
            if (token.Length != 32 || !_pending.Remove(TokenDigest(token), out var invitation)
                || clock.GetUtcNow() >= invitation.ExpiresAt)
                throw new UnauthorizedAccessException("配对码无效或已过期");
            var id = new NodeId(Guid.NewGuid());
            if (Mode == TransportMode.Mtls)
                return new(id, invitation.Policy, hardwareFingerprint, Issue(id, csr), []);

            var nodeToken = RandomNumberGenerator.GetBytes(32);
            var digest = TokenDigest(nodeToken);
            _tokens.Add(digest, new(id, digest, Mode));
            return new(id, invitation.Policy, hardwareFingerprint, null, nodeToken);
        }
    }

    public TokenIdentity AuthenticateToken(ReadOnlySpan<byte> token, TransportMode transport = TransportMode.Plain)
    {
        if (transport != Mode || Mode == TransportMode.Mtls || token.Length != 32)
            throw new UnauthorizedAccessException("节点令牌或传输模式无效");
        lock (_gate)
        {
            if (!_tokens.TryGetValue(TokenDigest(token), out var identity) || !IsValid(identity, clock.GetUtcNow()))
                throw new UnauthorizedAccessException("节点令牌无效或已吊销");
            return identity;
        }
    }

    public bool IsValid(NodeIdentity identity, DateTimeOffset now) => identity switch
    {
        TokenIdentity token => token.Mode == Mode && Mode != TransportMode.Mtls && !registry.IsRevoked(token),
        CertificateIdentity cert => Mode == TransportMode.Mtls && now < cert.ExpiresAt
            && !registry.IsRevoked(cert.Id, cert.Serial, now),
        _ => false
    };

    /// <summary>仅对已由 TLS 层验证私钥持有权的对端证书调用。业务帧不可提供此参数。</summary>
    public CertificateIdentity Authenticate(X509Certificate2 peer)
    {
        if (root is null) throw new UnauthorizedAccessException("未启用双向 TLS");
        var now = clock.GetUtcNow();
        var subject = peer.GetNameInfo(X509NameType.SimpleName, false);
        if (!Guid.TryParseExact(subject, "D", out var guid) || guid == Guid.Empty)
            throw new UnauthorizedAccessException("无节点身份");
        var id = new NodeId(guid);
        var identity = new CertificateIdentity(id, peer.GetCertHashString(HashAlgorithmName.SHA256),
            peer.SerialNumber, peer.NotAfter.ToUniversalTime());
        if (peer.Subject != $"CN={id}"
            || peer.Extensions["2.5.29.17"] is not { } san
            || !san.RawData.AsSpan().SequenceEqual(NodeCertificates.IdentityExtension(id).RawData)
            || !NodeCertificates.ChainsTo(peer, root, NodeCertificates.ClientAuth, now)
            || !IsValid(identity, now))
            throw new UnauthorizedAccessException("节点证书不可信或已失效");
        return identity;
    }

    public static bool NeedsRotation(X509Certificate2 peer, DateTimeOffset now) =>
        peer.NotAfter.ToUniversalTime() - now < Lifetime * 0.3;

    public X509Certificate2 Rotate(X509Certificate2 peer, ReadOnlySpan<byte> newCsr)
    {
        lock (_gate)
        {
            var identity = Authenticate(peer);
            var now = clock.GetUtcNow();
            if (!NeedsRotation(peer, now) || registry.Snapshot.SerialDeadlines.ContainsKey(identity.Serial))
                throw new InvalidOperationException("尚未到轮换时间或旧证已轮换");
            var next = Issue(identity.Id, newCsr);
            try
            {
                if (next.GetPublicKey().AsSpan().SequenceEqual(peer.GetPublicKey()))
                    throw new CryptographicException("轮换必须生成新密钥");
                registry.Retire(identity.Serial, now.AddHours(1));
                return next;
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }
    }

    private X509Certificate2 Issue(NodeId id, ReadOnlySpan<byte> csr)
    {
        // 默认校验 PKCS#10 签名。只取 P-256 公钥，丢弃申请方提供的主题和所有扩展。
        var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, out int read);
        using var key = request.PublicKey.GetECDsaPublicKey();
        if (read != csr.Length || key is null ||
            key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("需要完整的 P-256 签名请求");
        var client = new CertificateRequest(new X500DistinguishedName($"CN={id}"), request.PublicKey, HashAlgorithmName.SHA384);
        client.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        client.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        client.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(NodeCertificates.ClientAuth)], true));
        client.CertificateExtensions.Add(NodeCertificates.IdentityExtension(id));
        var now = clock.GetUtcNow();
        return client.Create(root!, now, now + Lifetime, RandomNumberGenerator.GetBytes(16));
    }

    private static string TokenDigest(ReadOnlySpan<byte> token) => Convert.ToHexString(SHA256.HashData(token));
}
