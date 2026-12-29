using System.Security.Cryptography;
using Pudding.TestCommon;
using PuddingExecution.Contracts;

namespace PuddingNode.CA.Tests;

[Trait("Component", "PuddingNode.CA")]
public sealed class TokenTests
{
    private readonly TestTimeProvider _clock = new();
    private readonly NodePolicy _policy = new("home", ["ws"], [], [], IsolationTier.Vm, EgressEnforcement.Strict);

    [Fact]
    public void PlainNeedsNoRootAndExchangesOneTimeCodeForIndependentLongLivedToken()
    {
        var authority = new PuddingNodeCA(new(), _clock);
        Assert.Equal(TransportMode.Plain, authority.Mode);
        var invite = authority.Invite(_policy);
        Assert.Empty(invite.CaPin);
        var enrollment = authority.Enroll(invite.Token, [], "device");
        Assert.Same(_policy, enrollment.Policy);
        Assert.Null(enrollment.Certificate);
        Assert.Equal(32, enrollment.NodeToken.Length);
        Assert.Throws<UnauthorizedAccessException>(() => authority.Enroll(invite.Token, [], "device"));
        Assert.Throws<UnauthorizedAccessException>(() => authority.AuthenticateToken(invite.Token));
        Assert.Throws<UnauthorizedAccessException>(() => authority.Enroll(enrollment.NodeToken, [], "device"));
        var copy = enrollment.NodeToken.ToArray();
        CryptographicOperations.ZeroMemory(enrollment.NodeToken);
        _clock.Advance(TimeSpan.FromDays(30));
        var identity = authority.AuthenticateToken(copy);
        Assert.Equal(enrollment.Id, identity.Id);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(copy)), identity.TokenDigest);
        Assert.Throws<UnauthorizedAccessException>(() => authority.AuthenticateToken(SHA256.HashData(copy)));
        Assert.Throws<UnauthorizedAccessException>(() => authority.AuthenticateToken(enrollment.NodeToken));
    }

    [Fact]
    public void RestoredRegistrationNeedsOnlyDigestAndCannotDowngradeTls()
    {
        var authority = new PuddingNodeCA(new(), _clock, TransportMode.Tls);
        var node = authority.Enroll(authority.Invite(_policy).Token, [], "device");
        var saved = authority.AuthenticateToken(node.NodeToken, TransportMode.Tls);
        var tls = new PuddingNodeCA(new(), _clock, TransportMode.Tls, registeredTokens: [saved]);
        Assert.Equal(node.Id, tls.AuthenticateToken(node.NodeToken, TransportMode.Tls).Id);
        var plain = new PuddingNodeCA(new(), _clock, registeredTokens: [saved]);
        Assert.Throws<UnauthorizedAccessException>(() => plain.AuthenticateToken(node.NodeToken));
        tls.Revocations.RevokeToken(saved.TokenDigest);
        var restarted = new PuddingNodeCA(new(tls.Revocations.Snapshot), _clock, TransportMode.Tls,
            registeredTokens: [saved]);
        Assert.Throws<UnauthorizedAccessException>(() => restarted.AuthenticateToken(node.NodeToken, TransportMode.Tls));
    }

    [Fact]
    public void DigestRevocationSurvivesReloadAndDoesNotAffectOtherTokens()
    {
        var registry = new RevokedNodeRegistry();
        var authority = new PuddingNodeCA(registry, _clock);
        var token = authority.Enroll(authority.Invite(_policy).Token, [], "first").NodeToken;
        var other = authority.Enroll(authority.Invite(_policy).Token, [], "second");
        var identity = authority.AuthenticateToken(token);
        var elsewhere = new RevokedNodeRegistry();
        elsewhere.RevokeToken(identity.TokenDigest.ToLowerInvariant());
        registry.Reload(elsewhere.Snapshot);
        registry.Reload(RevocationSnapshot.Empty);
        Assert.True(new RevokedNodeRegistry(registry.Snapshot).IsRevoked(identity));
        Assert.Throws<UnauthorizedAccessException>(() => authority.AuthenticateToken(token));
        Assert.Equal(other.Id, authority.AuthenticateToken(other.NodeToken).Id);
    }

    [Fact]
    public void ModeCannotBeSelectedBySupplyingOrOmittingCsr()
    {
        var plain = new PuddingNodeCA(new(), _clock);
        Assert.Throws<ArgumentException>(() => plain.Enroll(plain.Invite(_policy).Token, [1], "device"));
        Assert.Throws<ArgumentException>(() => new PuddingNodeCA(new(), _clock, TransportMode.Mtls));
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var root = PuddingNodeCA.CreateRoot(signingKey, _clock.GetUtcNow());
        var mtls = new PuddingNodeCA(root, new(), _clock);
        Assert.Throws<ArgumentException>(() => mtls.Enroll(mtls.Invite(_policy).Token, [], "device"));
        Assert.Throws<UnauthorizedAccessException>(() => mtls.AuthenticateToken(new byte[32], TransportMode.Mtls));
        Assert.Throws<UnauthorizedAccessException>(() => plain.Authenticate(root));
    }
}
