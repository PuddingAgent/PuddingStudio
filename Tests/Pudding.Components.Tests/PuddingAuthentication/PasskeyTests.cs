using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingAuthentication;

namespace Pudding.Components.Tests.Authentication;

[TestClass, TestCategory("Component.PuddingAuthentication")]
public sealed class PasskeyTests
{
    private const string Origin = "https://studio.example.org";
    private const string Domain = "studio.example.org";
    private static readonly MfaAccount Owner = new("alice", 1, 1);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();

    [TestCleanup]
    public void Cleanup() => _dir.Delete(true);

    private UserMfaStore Store() => new(_dir.FullName, "test", _ => throw new NotSupportedException(),
        (_, _) => false, TimeProvider.System);

    [TestMethod]
    public void ExactOriginsAndLocalFallback()
    {
        var service = new PasskeyService(Store(), TimeProvider.System, Domain, [Origin]);
        Assert.IsNull(service.StartLogin("a", Origin + ".example.org", null));
        Assert.IsNull(service.StartLogin("a", Origin + ":5000", null));
        Assert.IsNull(service.StartLogin("a", "http://studio.example.org", null));
        var local = new PasskeyService(Store(), TimeProvider.System, "localhost", []);
        const string address = "http://localhost:8201";
        Assert.IsNotNull(local.StartLogin("a", address, address));
        Assert.IsNull(local.StartLogin("a", "http://localhost:8202", address));
        Assert.IsNull(local.StartLogin("a", Origin, Origin));
    }

    [TestMethod]
    public async Task DiscoverableSignedAssertionsAndRevocation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var store = Store();
        var service = new PasskeyService(store, TimeProvider.System, Domain, [Origin]);
        var registration = service.StartRegistration("a", Origin, null, Owner, "stamp", "Alice", "Laptop")!;
        var selection = registration.PublicKey.GetProperty("authenticatorSelection");
        Assert.AreEqual("required", selection.GetProperty("userVerification").GetString());
        Assert.AreEqual("required", selection.GetProperty("residentKey").GetString());
        var handle = registration.PublicKey.GetProperty("user").GetProperty("id").GetString()!;
        Assert.IsFalse(await service.FinishRegistrationAsync("a", registration.ChallengeId, Owner with { Id = 2 },
            "stamp", default, default));

        var point = key.ExportParameters(false).Q;
        // 固定的 ES256 测试公钥前缀，生产代码由 Fido2NetLib 解析 COSE。
        byte[] cose = [..Convert.FromHexString("A5010203262001215820"), ..point.X!, 0x22, 0x58, 0x20, ..point.Y!];
        var saved = new SavedPasskey(new(id, "Laptop", DateTimeOffset.UtcNow, null), cose, 0, Guid.Empty, Domain);
        Assert.IsTrue(store.AddPasskey(Owner, saved));
        Assert.IsFalse(store.AddPasskey(new("bob", 2, 4), saved));
        Assert.AreEqual("Laptop", store.Describe(Owner).Passkeys.Single().DisplayName);
        Assert.DoesNotContain("PublicKey", JsonSerializer.Serialize(store.Describe(Owner)));

        store = Store();
        service = new PasskeyService(store, TimeProvider.System, Domain, [Origin]);
        PasskeyOptions Begin() => service.StartLogin("a", Origin, null)!;
        Task<MfaAccount?> Login(PasskeyOptions opts, byte counter, string origin = Origin, bool uv = true,
            string? ownerHandle = null, bool badSignature = false)
        {
            var client = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "webauthn.get", origin, challenge = opts.PublicKey.GetProperty("challenge")
            });
            byte[] auth = [.. SHA256.HashData(Encoding.ASCII.GetBytes(Domain)), uv ? (byte)5 : (byte)1, 0, 0, 0, counter];
            byte[] data = [.. auth, .. SHA256.HashData(client)];
            var sig = key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            if (badSignature) sig[^1] ^= 1;
            var raw = JsonSerializer.SerializeToElement(new
            {
                id, rawId = id, type = "public-key", clientExtensionResults = new { },
                response = new
                {
                    clientDataJSON = Base64Url.EncodeToString(client), authenticatorData = Base64Url.EncodeToString(auth),
                    signature = Base64Url.EncodeToString(sig), userHandle = ownerHandle ?? handle
                }
            });
            return service.FinishLoginAsync("a", opts.ChallengeId, raw, default);
        }

        var challenge = Begin();
        Assert.AreEqual(Owner, await Login(challenge, 1));
        Assert.IsNull(await Login(challenge, 2));
        Assert.IsNull(await Login(Begin(), 1));
        Assert.IsNull(await Login(Begin(), 2, "https://other.example.org"));
        Assert.IsNull(await Login(Begin(), 2, uv: false));
        Assert.IsNull(await Login(Begin(), 2, ownerHandle: "AQID"));
        Assert.IsNull(await Login(Begin(), 2, badSignature: true));
        Assert.AreEqual(Owner, await Login(Begin(), 2));
        Assert.IsNotNull(store.Describe(Owner).Passkeys.Single().LastUsedAtUtc);
        Assert.IsFalse(store.RemovePasskey(Owner with { Id = 2 }, id));
        Assert.IsTrue(store.RemovePasskey(Owner, id));
        Assert.IsFalse(store.RecordAssertion(Owner, saved, 3));
        Assert.IsNull(await Login(Begin(), 3));
        Assert.IsEmpty(Store().Describe(Owner).Passkeys);
    }
}
