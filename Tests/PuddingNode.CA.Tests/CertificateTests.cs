using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Pudding.TestCommon;
using PuddingExecution.Contracts;

namespace PuddingNode.CA.Tests;

[Trait("Component", "PuddingNode.CA")]
public sealed class CertificateTests : IDisposable
{
    private readonly TestTimeProvider _clock = new();
    private readonly RevokedNodeRegistry _registry = new();
    private readonly ECDsa _key = NodeCertificates.CreateKey();
    private readonly X509Certificate2 _root;
    private readonly PuddingNodeCA _ca;
    private readonly NodePolicy _policy = new("home", ["ws"], [], [], IsolationTier.Vm, EgressEnforcement.Strict);

    public CertificateTests()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        _root = PuddingNodeCA.CreateRoot(signingKey, _clock.GetUtcNow());
        _ca = new(_root, _registry, _clock);
    }

    private NodeEnrollment Enroll() => _ca.Enroll(_ca.Invite(_policy).Token, NodeCertificates.CreateCsr(_key), "device");

    [Fact]
    public void CallerControlsOnlyKeyNotSubjectOrExtensions()
    {
        var csr = new CertificateRequest("CN=administrator", _key, HashAlgorithmName.SHA256);
        csr.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
        var enrollment = _ca.Enroll(_ca.Invite(_policy).Token, csr.CreateSigningRequest(), "device");
        using var cert = enrollment.Certificate;
        Assert.NotNull(cert);
        Assert.Empty(enrollment.NodeToken);
        Assert.Equal(TransportMode.Mtls, _ca.Mode);
        Assert.Equal(cert.GetCertHashString(HashAlgorithmName.SHA256), _ca.Authenticate(cert).Fingerprint);
        Assert.Same(_policy, enrollment.Policy);
        Assert.Equal(enrollment.Id, _ca.Authenticate(cert).Id);
        Assert.Equal($"CN={enrollment.Id}", cert.Subject);
        Assert.Equal($"spiffe://pudding.studio/node/{enrollment.Id}", cert.GetNameInfo(X509NameType.UrlName, false));
        Assert.False(cert.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.False(cert.HasPrivateKey);
        using var local = cert.CopyWithPrivateKey(_key);
        Assert.True(local.HasPrivateKey);
        Assert.Equal(TimeSpan.FromDays(7), cert.NotAfter.ToUniversalTime() - cert.NotBefore.ToUniversalTime());
    }

    [Fact]
    public void PairingRequiresPinnedServerChainAndDnsName()
    {
        var code = _ca.Invite(_policy);
        Assert.Equal(32, code.Token.Length);
        Assert.DoesNotContain(Convert.ToHexString(code.Token), code.ToString());
        var server = new CertificateRequest("CN=core.test", _key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("core.test");
        server.CertificateExtensions.Add(san.Build());
        server.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
        var now = _clock.GetUtcNow();
        using var leaf = server.Create(_root, now.AddSeconds(-1), now.AddDays(1), [1]);
        Assert.True(NodeCertificates.VerifyServer(leaf, "core.test", _root, code.CaPin, now));
        Assert.False(NodeCertificates.VerifyServer(leaf, "wrong.test", _root, code.CaPin, now));
        Assert.False(NodeCertificates.VerifyServer(leaf, "core.test", _root, "sha256:bad", now));
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Authenticate(leaf));
    }

    [Fact]
    public void SingleUseIsAtomicUnderConcurrentRedemption()
    {
        var code = _ca.Invite(_policy);
        var csr = NodeCertificates.CreateCsr(_key);
        int count = 0;
        Parallel.For(0, 8, _ =>
        {
            try
            {
                using var cert = _ca.Enroll(code.Token, csr, "device").Certificate;
                Interlocked.Increment(ref count);
            }
            catch (UnauthorizedAccessException) { }
        });
        Assert.Equal(1, count);
    }

    [Fact]
    public void RejectsExpiredCodeWrongCurveAndInvalidCsrSignature()
    {
        var code = _ca.Invite(_policy);
        _clock.Advance(TimeSpan.FromMinutes(15));
        var csr = NodeCertificates.CreateCsr(_key);
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Enroll(code.Token, csr, "device"));
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<CryptographicException>(() => _ca.Enroll(_ca.Invite(_policy).Token, NodeCertificates.CreateCsr(wrong), "device"));
        csr[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => _ca.Enroll(_ca.Invite(_policy).Token, csr, "device"));
    }

    [Fact]
    public void RotationKeepsIdentityAndLimitsOldKeyToOneHour()
    {
        using var original = Enroll().Certificate;
        Assert.NotNull(original);
        var id = _ca.Authenticate(original).Id;
        using var key = NodeCertificates.CreateKey();
        var csr = NodeCertificates.CreateCsr(key);
        Assert.Throws<InvalidOperationException>(() => _ca.Rotate(original, csr));
        _clock.Advance(TimeSpan.FromDays(5));
        Assert.True(PuddingNodeCA.NeedsRotation(original, _clock.GetUtcNow()));
        Assert.Throws<CryptographicException>(() => _ca.Rotate(original, NodeCertificates.CreateCsr(_key)));
        using var next = _ca.Rotate(original, csr);
        Assert.NotEqual(next.SerialNumber, original.SerialNumber);
        Assert.Throws<InvalidOperationException>(() => _ca.Rotate(original, csr));
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(id, _ca.Authenticate(original).Id);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Authenticate(original));
        Assert.Equal(id, _ca.Authenticate(next).Id);
        _clock.Advance(TimeSpan.FromDays(7));
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Authenticate(next));
    }

    [Fact]
    public void DifferentRootAndRevokedNodeCannotAuthenticateOrRotate()
    {
        var enrolled = Enroll();
        using var cert = enrolled.Certificate;
        Assert.NotNull(cert);
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var other = PuddingNodeCA.CreateRoot(signingKey, _clock.GetUtcNow());
        Assert.Throws<UnauthorizedAccessException>(() => new PuddingNodeCA(other, _registry, _clock).Authenticate(cert));
        _registry.Revoke(enrolled.Id);
        _clock.Advance(TimeSpan.FromDays(5));
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Authenticate(cert));
        Assert.Throws<UnauthorizedAccessException>(() => _ca.Rotate(cert, NodeCertificates.CreateCsr(_key)));
    }

    [Fact]
    public void SerialRevocationSurvivesReloadAndStaleSnapshot()
    {
        using var cert = Enroll().Certificate;
        Assert.NotNull(cert);
        var saved = RevocationSnapshot.Empty;
        var registry = new RevokedNodeRegistry(persist: s => saved = s);
        registry.RevokeSerial(cert.SerialNumber.ToLowerInvariant());
        var restored = new RevokedNodeRegistry(saved);
        restored.Reload(RevocationSnapshot.Empty);
        Assert.Throws<UnauthorizedAccessException>(() => new PuddingNodeCA(_root, restored, _clock).Authenticate(cert));
    }

    public void Dispose()
    {
        _key.Dispose();
        _root.Dispose();
    }
}
