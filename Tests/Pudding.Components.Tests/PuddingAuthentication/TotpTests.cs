using System.Security.Cryptography;
using System.Text;
using PuddingAuthentication;

namespace Pudding.Components.Tests.Authentication;

[TestClass, TestCategory("Component.PuddingAuthentication")]
public sealed class TotpTests
{
    private sealed class TotpTestClock : TimeProvider
    {
        public long Seconds = 1_800_000_000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
    }

    [TestMethod]
    public void NoProductionDependencies() => ComponentAssemblySettings.VerifyComponent("PuddingAuthentication");

    [TestMethod]
    [DataRow(59L, "287082")]
    [DataRow(1111111109L, "081804")]
    [DataRow(1111111111L, "050471")]
    [DataRow(1234567890L, "005924")]
    [DataRow(2000000000L, "279037")]
    [DataRow(20000000000L, "353130")]
    public void Rfc6238Sha1SixDigits(long seconds, string expected)
    {
        var secret = "12345678901234567890"u8.ToArray();
        Assert.AreEqual(expected, TotpAlgorithm.ComputeCode(secret, seconds / 30));
        Assert.AreEqual("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", TotpAlgorithm.Base32(secret));
        var now = DateTimeOffset.FromUnixTimeSeconds(seconds);
        Assert.IsTrue(TotpAlgorithm.Verify(secret, expected, now.AddSeconds(30), null, out var step));
        Assert.IsFalse(TotpAlgorithm.Verify(secret, expected, now, step, out _));
        Assert.IsFalse(TotpAlgorithm.Verify(secret, expected, now.AddSeconds(60), null, out _));
    }

    [TestMethod]
    public void ChallengesBoundToIpExpiringAndSingleUse()
    {
        var clock = new TotpTestClock();
        var store = new MfaChallengeStore<string>(clock);
        var id = store.Issue("a", "u");
        Assert.IsNull(store.Take(id, "b"));
        Assert.AreEqual("u", store.Peek(id, "a"));
        Assert.AreEqual(1, Enumerable.Range(0, 16).AsParallel().Count(_ => store.Take(id, "a") != null));
        id = store.Issue("a", "u");
        clock.Seconds += 300;
        Assert.IsNull(store.Take(id, "a"));
        id = store.Issue("a", "u");
        clock.Seconds++;
        for (int i = 0; i < 2048; i++) store.Issue("a", "u");
        Assert.IsNull(store.Take(id, "a"));
    }

    [TestMethod]
    public void SetupConfirmRestartConcurrentConsumptionAndDisable()
    {
        var clock = new TotpTestClock();
        var path = Directory.CreateTempSubdirectory();
        var account = new MfaAccount("alice", 42, 14);
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        UserMfaStore Open(string key = "test") => new(path.FullName, key, Hash, (p,h) => Hash(p) == h, clock);
        try
        {
            var store = Open();
            var setup = store.Begin(account)!;
            Assert.IsFalse(store.Describe(account).TotpEnabled);
            Assert.StartsWith("otpauth://totp/PuddingStudio:alice?", setup.OtpAuthUri);
            string Code() => TotpAlgorithm.ComputeCode(TotpAlgorithm.DecodeBase32(setup.ManualKey), clock.Seconds / 30);
            clock.Seconds += 601;
            Assert.IsNull(store.Confirm(account, Code()));
            setup = store.Begin(account)!;
            Assert.IsNull(store.Confirm(account, "abcdef"));
            var codes = store.Confirm(account, Code())!;
            Assert.HasCount(8, codes.Distinct().ToArray());
            Assert.IsNull(store.Begin(account));
            Assert.IsNull(store.Confirm(account, Code()));
            var json = File.ReadAllText(Path.Combine(path.FullName, "auth", "mfa", "alice.json"));
            Assert.DoesNotContain(setup.ManualKey, json);
            Assert.IsFalse(codes.Any(json.Contains));
            Assert.Contains("v1:", json);
            store = Open();
            Assert.IsFalse(store.Verify(account, Code(), false));
            clock.Seconds += 30;
            Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => Open("other").Verify(account, Code(), false));
            Assert.AreEqual(1, Enumerable.Range(0, 8).AsParallel().Count(_ => store.Verify(account, Code(), false)));
            Assert.AreEqual(1, Enumerable.Range(0, 8).AsParallel().Count(_ => store.Verify(account, codes[0], true)));
            Assert.AreEqual(7, Open().Describe(account).RecoveryCodesRemaining);
            Assert.IsFalse(store.Verify(account with { Id = 43 }, codes[1], true));
            Assert.IsTrue(store.Verify(account, codes[1], true, disable: true));
            Assert.IsFalse(Open().Describe(account).TotpEnabled);
            Assert.AreEqual(0, store.Describe(account).RecoveryCodesRemaining);
        }
        finally { path.Delete(true); }
    }
}
