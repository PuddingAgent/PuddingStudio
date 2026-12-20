using System.Text;
using github.hyfree.GM;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
public sealed class DigestServiceTests
{
    [TestMethod]
    public void Sm3_Gmt0004_StandardVectors_Match()
    {
        // GM/T 0004-2012 Example 1: "abc"
        var digest1 = DigestService.Hash("sm3", Encoding.ASCII.GetBytes("abc"));
        Assert.AreEqual(
            "66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0",
            Convert.ToHexString(digest1).ToLowerInvariant());

        // GM/T 0004-2012 Example 2: 64 bytes "abcd" repeated 16 times
        var msg64 = string.Concat(Enumerable.Repeat("abcd", 16));
        var digest2 = DigestService.Hash("sm3", Encoding.ASCII.GetBytes(msg64));
        Assert.AreEqual(
            "debe9ff92275b8a138604889c18e5a4d6fdb70e5387e5765293dcba39c0c5732",
            Convert.ToHexString(digest2).ToLowerInvariant());
    }

    [TestMethod]
    public void StandardHashes_Abc_Vectors_Match()
    {
        var abc = Encoding.ASCII.GetBytes("abc");

        Assert.AreEqual("900150983cd24fb0d6963f7d28e17f72",
            Convert.ToHexString(DigestService.Hash("md5", abc)).ToLowerInvariant());
        Assert.AreEqual("a9993e364706816aba3e25717850c26c9cd0d89d",
            Convert.ToHexString(DigestService.Hash("sha1", abc)).ToLowerInvariant());
        Assert.AreEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            Convert.ToHexString(DigestService.Hash("sha256", abc)).ToLowerInvariant());
        Assert.AreEqual("cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7",
            Convert.ToHexString(DigestService.Hash("sha384", abc)).ToLowerInvariant());
        Assert.AreEqual("ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f",
            Convert.ToHexString(DigestService.Hash("sha512", abc)).ToLowerInvariant());
        Assert.AreEqual("3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532",
            Convert.ToHexString(DigestService.Hash("sha3-256", abc)).ToLowerInvariant());
    }

    [TestMethod]
    public async Task StreamingHash_Matches_InMemoryHash_Across_MultiChunk_Input()
    {
        var data = new byte[200_000];
        new Random(42).NextBytes(data);

        foreach (var alg in new[] { "md5", "sha1", "sha256", "sha384", "sha512", "sha3-256", "sm3" })
        {
            var expected = DigestService.Hash(alg, data);
            await using var ms = new MemoryStream(data);
            var actual = await DigestService.HashStreamAsync(alg, ms);
            CollectionAssert.AreEqual(expected, actual, $"Stream mismatch for {alg}");
        }
    }

    [TestMethod]
    public void Hmac_Rfc4231_Sha256_And_Sm3_Match()
    {
        // RFC 4231 Test Case 2: key = "Jefe", data = "what do ya want for nothing?"
        var macSha256 = DigestService.Hmac("sha256",
            Encoding.ASCII.GetBytes("Jefe"),
            Encoding.ASCII.GetBytes("what do ya want for nothing?"));
        Assert.AreEqual(
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            Convert.ToHexString(macSha256).ToLowerInvariant());

        // HMAC-SM3 cross-check with github.hyfree.GM
        var key = Encoding.UTF8.GetBytes("sm3-hmac-key");
        var data = Encoding.UTF8.GetBytes("sm3-hmac-payload");
        var actualSm3 = DigestService.Hmac("sm3", key, data);
        var gmSm3 = new GMService().Hmac(data, key);
        CollectionAssert.AreEqual(gmSm3, actualSm3);
    }

    [TestMethod]
    public void Pbkdf2_Sha256_And_Sm3_Vectors_Match()
    {
        // RFC 7914 / PBKDF2-HMAC-SHA256 vector: password="password", salt="salt", c=1, dkLen=32
        var dkSha256 = DigestService.Pbkdf2(
            "hmac_sha256",
            Encoding.ASCII.GetBytes("password"),
            Encoding.ASCII.GetBytes("salt"),
            iterations: 1,
            dkLen: 32);
        Assert.AreEqual(
            "120fb6cffcf8b32c43e7225256c4f837a86548c92ccc35480805987cb70be17b",
            Convert.ToHexString(dkSha256).ToLowerInvariant());

        // PBKDF2-HMAC-SM3 cross-check with github.hyfree.GM
        var pass = Encoding.UTF8.GetBytes("password");
        var salt = Encoding.UTF8.GetBytes("salt");
        var dkSm3 = DigestService.Pbkdf2("hmac_sm3", pass, salt, iterations: 100, dkLen: 48);
        var gmDkSm3 = new GMService().PBKDF2_SM3(pass, salt, 100, 48);
        CollectionAssert.AreEqual(gmDkSm3, dkSm3);
    }

    [TestMethod]
    public void Hkdf_Rfc5869_Sha256_And_Sm3_Match()
    {
        // RFC 5869 Test Case 1 (SHA-256)
        var ikm = Convert.FromHexString("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b");
        var salt = Convert.FromHexString("000102030405060708090a0b0c");
        var info = Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9");
        var okm = DigestService.Hkdf("sha256", ikm, salt, info, 42);
        Assert.AreEqual(
            "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865",
            Convert.ToHexString(okm).ToLowerInvariant());

        // HKDF-SM3 cross-check with github.hyfree.GM (explicit salt & empty salt)
        var sm3Okm = DigestService.Hkdf("sm3", ikm, salt, info, 42);
        var gmOkm = new GMService().HKDF(ikm, salt, info, 42);
        CollectionAssert.AreEqual(gmOkm, sm3Okm);

        var sm3ZeroSalt = DigestService.Hkdf("sm3", ikm, null, info, 32);
        var gmZeroSalt = new GMService().HKDF(ikm, new byte[32], info, 32);
        CollectionAssert.AreEqual(gmZeroSalt, sm3ZeroSalt);
    }

    [TestMethod]
    public void Identify_Recognizes_Common_Hashes_By_Hex_And_Base64()
    {
        var sha256Hex = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        var idHex = DigestService.Identify(sha256Hex);
        Assert.AreEqual("hex", idHex.DetectedEncoding);
        Assert.AreEqual(32, idHex.ByteLength);
        Assert.IsTrue(idHex.Candidates.Any(c => c.Algorithm == "sha256"));
        Assert.IsTrue(idHex.Candidates.Any(c => c.Algorithm == "sm3"));

        var md5B64 = Convert.ToBase64String(DigestService.Hash("md5", Encoding.ASCII.GetBytes("abc")));
        var idB64 = DigestService.Identify(md5B64);
        Assert.AreEqual("base64", idB64.DetectedEncoding);
        Assert.AreEqual(16, idB64.ByteLength);
        Assert.AreEqual("md5", idB64.Candidates[0].Algorithm);
    }
}
