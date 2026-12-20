using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
public sealed class Pkcs7VerifierTests
{
    // Test.txt: only SignatureData and the exact UTF-8 OrgBusinessText, both Base64.
    private static (byte[] P7, byte[] Content) CfcaSample()
    {
        using var stream = typeof(Pkcs7VerifierTests).Assembly.GetManifestResourceStream(
            typeof(Pkcs7VerifierTests), "CfcaTest.txt")!;
        using var reader = new StreamReader(stream);
        return (Convert.FromBase64String(reader.ReadLine()!), Convert.FromBase64String(reader.ReadLine()!));
    }

    [TestMethod]
    public void CfcaSample_OnlyCfcaMatches()
    {
        var (p7, content) = CfcaSample();
        var result = Pkcs7Verifier.Verify(p7, content);

        Assert.IsTrue(result.Valid);
        Assert.AreEqual("cfca", result.MatchedMode);
        Assert.IsTrue(result.Detached);
        Assert.AreEqual("1.2.156.10197.6.1.4.2.2", result.ContentTypeOid);
        Assert.AreEqual("1.2.156.10197.1.401", result.DigestAlgorithmOid);
        Assert.AreEqual("1.2.156.10197.1.301.1", result.SignatureAlgorithmOid);
        Assert.AreEqual("4067830675", result.Signer.SerialHex);
        StringAssert.Contains(result.Signer.Issuer, "CFCA ACS TEST SM2 OCA31");
        Assert.AreEqual(732, result.ContentLength);
        Assert.IsFalse(result.ContentTruncated);
        Assert.AreEqual(Convert.ToHexStringLower(content), result.ContentHex);
        Assert.AreEqual("27b0916ed627f34f70c990f24814709d49a79f9737b51db20acfd9457068b21a", result.Sm3Hex);
        Assert.AreEqual("J7CRbtYn809wyZDySBRwnUmnn5c3tR2yCs/ZRXBosho=", result.Sm3Base64);
        Assert.AreEqual("4a3743526274596e38303977795a4479534252776e556d6e6e3563337452327943732f5a5258426f73686f3d",
            result.Sm3Base64AsciiHex);
        Assert.AreEqual("9929c6c54b35444fab0917cbcd04c416c25961aa6444f0d8fc8cd05f6722c4a2", result.ZaHex);
        Assert.AreEqual("f7996fa3c5f698804013515a52a305e48fe0d42b8379f88dfcd2e1263db43521", result.RHex);
        Assert.AreEqual("82fb2f424886205d6406cc91c128afd31fbbccb332826479adf5ae83c51a42b8", result.SHex);
        Assert.AreEqual($"3046022100{result.RHex}022100{result.SHex}", result.SignatureHex);
        Assert.AreEqual("7a949ee70e7cb8dda41a1dec13cbb5b83d98c173943657dc570c9ba0c8f936b6", result.THex);
        Assert.AreEqual("1bcf86d91b0cbb97fbef363ef0fd7f454e52527c098ccaac57f9733f110fded8", result.X1Hex);
        Assert.AreEqual("e28401e61cb77eef46f6d96a6671096452f6bba4c67f1918a1b0385a237dbcf8", result.Y1Hex);

        var attempts = result.Attempts;
        CollectionAssert.AreEqual(new[] { "standard", "digest", "cfca" }, attempts.Select(a => a.Mode).ToArray());
        Assert.AreEqual("de30922b89768c026cedc4406dadadbd11ea77bb09dfe40f33744e7dd74ae5fe", attempts[0].EHex);
        Assert.AreEqual(result.Sm3Hex, attempts[1].EHex);
        Assert.AreEqual("dbc9e8caaae9dce844241b1b61a5869f418e81af79ed2de1a4d96de72ca45649", attempts[2].EHex);
        CollectionAssert.AreEqual(new[] { false, false, true }, attempts.Select(a => a.Verdict).ToArray());
        Assert.AreEqual(result.RHex, attempts[2].ComputedRHex);
    }

    [TestMethod]
    public void CfcaSample_TamperedContentAndWrongIdFail()
    {
        var (p7, content) = CfcaSample();
        Assert.IsFalse(Pkcs7Verifier.Verify(p7, content, "wrong"u8.ToArray()).Valid);
        content[^1] ^= 1;
        var result = Pkcs7Verifier.Verify(p7, content);
        Assert.IsFalse(result.Valid);
        Assert.IsNull(result.MatchedMode);
        Assert.IsTrue(result.Attempts.All(a => !a.Verdict));
    }

    [TestMethod]
    public void Standard_DerEmbedded_CustomId_TruncatesOnlyPreview()
    {
        var content = new byte[4097];
        content[^1] = 42;
        var id = Encoding.UTF8.GetBytes("测试 ID");
        var p7 = CreateSignedData(content, id, embedded: true).GetDerEncoded();
        var result = Pkcs7Verifier.Verify(p7, userId: id);

        Assert.IsTrue(result.Valid);
        Assert.AreEqual("standard", result.MatchedMode);
        Assert.IsFalse(result.Detached);
        Assert.AreEqual("1.2.840.113549.1.7.2", result.ContentTypeOid);
        Assert.AreEqual("1.2.156.10197.1.501", result.SignatureAlgorithmOid);
        Assert.AreEqual(4097, result.ContentLength);
        Assert.AreEqual(2048, result.ContentHex.Length);
        Assert.IsTrue(result.ContentTruncated);
        Assert.AreEqual(Convert.ToHexStringLower(SmCryptoService.Sm3Hash(content)), result.Sm3Hex);
        Assert.IsFalse(Pkcs7Verifier.Verify(p7).Valid);
        Assert.ThrowsExactly<ArgumentException>(() => Pkcs7Verifier.Verify(p7, content, id));
    }

    [TestMethod]
    public void Digest_BerDetached_EmptyContentIsDistinctFromMissing()
    {
        byte[] content = [];
        var envelope = CreateSignedData(content, "id"u8.ToArray(), embedded: false, digestOnly: true);
        var p7 = new BerSequence(envelope.ContentType, new BerTaggedObject(true, 0, envelope.Content)).GetEncoded();
        Assert.AreEqual(0x80, (int)p7[1]); // Indefinite-length BER.
        Assert.ThrowsExactly<ArgumentException>(() => Pkcs7Verifier.Verify(p7));
        var result = Pkcs7Verifier.Verify(p7, content);
        Assert.AreEqual("digest", result.MatchedMode);
        Assert.AreEqual(result.Sm3Hex, result.Attempts[1].EHex);
        Assert.IsFalse(Pkcs7Verifier.Verify(p7, [0]).Valid);
    }

    [TestMethod]
    public void SelectsSignerAmongCertificatesAndRejectsAmbiguity()
    {
        var (p7, content) = CfcaSample();
        var envelope = ContentInfo.GetInstance(p7);
        var data = SignedData.GetInstance(envelope.Content);
        var other = SignedData.GetInstance(CreateSignedData(content, [1], embedded: false).Content);
        byte[] WithCertificates(Asn1Set certificates)
        {
            var changed = new SignedData(data.DigestAlgorithms, data.EncapContentInfo, certificates,
                data.CRLs, data.SignerInfos);
            return new ContentInfo(envelope.ContentType, changed).GetDerEncoded();
        }

        var cert = data.Certificates[0];
        var result = Pkcs7Verifier.Verify(WithCertificates(new DerSet(other.Certificates[0], cert)), content);
        Assert.AreEqual("cfca", result.MatchedMode);
        Assert.ThrowsExactly<FormatException>(() => Pkcs7Verifier.Verify(WithCertificates(new DerSet(cert, cert)), content));
    }

    [TestMethod]
    public void RejectsInvalidSignatureScalars()
    {
        var (p7, content) = CfcaSample();
        var data = SignedData.GetInstance(ContentInfo.GetInstance(p7).Content);
        var signer = SignerInfo.GetInstance(data.SignerInfos[0]);
        var n = GMNamedCurves.GetByName("sm2p256v1").N;
        foreach (var r in new[] { BigInteger.Zero, n.Subtract(BigInteger.One) })
        {
            // r = 0 or t = (n-1 + 1) mod n = 0.
            var der = new DerSequence(new DerInteger(r), new DerInteger(1)).GetDerEncoded();
            var changed = new SignerInfo(signer.SignerID, signer.DigestAlgorithm, signer.SignedAttrs,
                signer.SignatureAlgorithm, new DerOctetString(der), null);
            Assert.ThrowsExactly<FormatException>(() => Pkcs7Verifier.Verify(ReplaceSigner(data, changed), content));
        }
    }

    [TestMethod]
    public void RequiresMatchingIssuerAndSerial()
    {
        var (p7, content) = CfcaSample();
        var data = SignedData.GetInstance(ContentInfo.GetInstance(p7).Content);
        var signer = SignerInfo.GetInstance(data.SignerInfos[0]);
        var id = IssuerAndSerialNumber.GetInstance(signer.SignerID.ID);
        foreach (var mismatch in new[]
        {
            new IssuerAndSerialNumber(new X509Name("CN=Other"), id.SerialNumber),
            new IssuerAndSerialNumber(id.Issuer, BigInteger.One),
        })
        {
            var changed = new SignerInfo(new SignerIdentifier(mismatch), signer.DigestAlgorithm,
                signer.SignedAttrs, signer.SignatureAlgorithm, signer.Signature, signer.UnsignedAttrs);
            Assert.ThrowsExactly<FormatException>(() => Pkcs7Verifier.Verify(ReplaceSigner(data, changed), content));
        }
    }

    [TestMethod]
    public void RejectsSignedAttributesAndUnrelatedAlgorithms()
    {
        var (p7, content) = CfcaSample();
        var data = SignedData.GetInstance(ContentInfo.GetInstance(p7).Content);
        var signer = SignerInfo.GetInstance(data.SignerInfos[0]);
        var wrong = new AlgorithmIdentifier(new DerObjectIdentifier("1.2.840.113549.1.1.1"));
        foreach (var changed in new[]
        {
            new SignerInfo(signer.SignerID, signer.DigestAlgorithm, new DerSet(), signer.SignatureAlgorithm, signer.Signature, null),
            new SignerInfo(signer.SignerID, wrong, signer.SignedAttrs, signer.SignatureAlgorithm, signer.Signature, null),
            new SignerInfo(signer.SignerID, signer.DigestAlgorithm, signer.SignedAttrs, wrong, signer.Signature, null),
        })
        {
            Assert.ThrowsExactly<NotSupportedException>(() => Pkcs7Verifier.Verify(ReplaceSigner(data, changed), content));
        }
    }

    private static byte[] ReplaceSigner(SignedData data, SignerInfo changed)
    {
        var replaced = new SignedData(data.DigestAlgorithms, data.EncapContentInfo, data.Certificates,
            data.CRLs, new DerSet(changed));
        return new ContentInfo(CmsObjectIdentifiers.SignedData, replaced).GetDerEncoded();
    }

    private static ContentInfo CreateSignedData(byte[] content, byte[] id, bool embedded, bool digestOnly = false)
    {
        var generator = new ECKeyPairGenerator();
        generator.Init(new ECKeyGenerationParameters(GMObjectIdentifiers.sm2p256v1, new SecureRandom()));
        var key = generator.GenerateKeyPair();
        var name = new X509Name("CN=SM2 test");
        var builder = new X509V3CertificateGenerator();
        builder.SetSerialNumber(BigInteger.One);
        builder.SetIssuerDN(name);
        builder.SetSubjectDN(name);
        builder.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        builder.SetNotAfter(DateTime.UtcNow.AddDays(1));
        builder.SetPublicKey(key.Public);
        var cert = builder.Generate(new Asn1SignatureFactory("SM3WITHSM2", key.Private)).CertificateStructure;

        var signer = digestOnly ? new DigestSigner(SmCryptoService.Sm3Hash(content)) : new SM2Signer();
        signer.Init(true, new ParametersWithID(key.Private, id));
        signer.BlockUpdate(content, 0, content.Length);
        var digest = new AlgorithmIdentifier(GMObjectIdentifiers.sm3);
        var sid = new SignerIdentifier(new IssuerAndSerialNumber(cert));
        var info = new SignerInfo(sid, digest, (Asn1Set?)null, new AlgorithmIdentifier(GMObjectIdentifiers.sm2sign_with_sm3),
            new DerOctetString(signer.GenerateSignature()), null);
        var body = new ContentInfo(CmsObjectIdentifiers.Data, embedded ? new DerOctetString(content) : null);
        var data = new SignedData(new DerSet(digest), body, new DerSet(cert), null, new DerSet(info));
        return new ContentInfo(CmsObjectIdentifiers.SignedData, data);
    }

    // Keep Bouncy Castle's signing equation and supply the explicit e used by digest-only signers.
    private sealed class DigestSigner(byte[] digest) : SM2Signer
    {
        protected override BigInteger CalculateE(BigInteger n, byte[] message) => new(1, digest);
    }
}
