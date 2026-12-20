using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
public sealed class RsaAndX509Tests
{
    [TestMethod]
    public void Rsa_SignVerify_EncryptDecrypt_And_ParseKey_AllFormats()
    {
        var pair = RsaCryptoService.GenerateKeyPair(2048);
        Assert.AreEqual(2048, pair.KeySizeBits);

        var msg = Encoding.UTF8.GetBytes("RSA round-trip message");

        // PKCS#1 v1.5 sign/verify
        var sigPkcs1 = RsaCryptoService.Sign(msg, pair.PrivateKeyPem, "pkcs1", "sha256");
        Assert.IsTrue(RsaCryptoService.Verify(msg, sigPkcs1, pair.PublicKeyPem, "pkcs1", "sha256"));
        var badMsg = Encoding.UTF8.GetBytes("RSA round-trip messagE");
        Assert.IsFalse(RsaCryptoService.Verify(badMsg, sigPkcs1, pair.PublicKeyPem, "pkcs1", "sha256"));

        // PSS sign/verify with SHA-384 and SHA-512
        var sigPss = RsaCryptoService.Sign(msg, pair.PrivateKeyPem, "pss", "sha384");
        Assert.IsTrue(RsaCryptoService.Verify(msg, sigPss, pair.PublicKeyPem, "pss", "sha384"));

        // OAEP SHA-256 encrypt/decrypt
        var ctOaep = RsaCryptoService.Encrypt(msg, pair.PublicKeyPem, "oaep", "sha256");
        var ptOaep = RsaCryptoService.Decrypt(ctOaep, pair.PrivateKeyPem, "oaep", "sha256");
        CollectionAssert.AreEqual(msg, ptOaep);

        // PKCS#1 v1.5 encrypt/decrypt
        var ctPkcs1 = RsaCryptoService.Encrypt(msg, pair.PublicKeyPem, "pkcs1", "sha256");
        var ptPkcs1 = RsaCryptoService.Decrypt(ctPkcs1, pair.PrivateKeyPem, "pkcs1", "sha256");
        CollectionAssert.AreEqual(msg, ptPkcs1);

        // Parse PKCS#8 private PEM, SPKI public PEM, PKCS#1 PEM, and DER Base64
        var privInfo = RsaCryptoService.ParseKey(pair.PrivateKeyPem);
        var pubInfo = RsaCryptoService.ParseKey(pair.PublicKeyPem);
        Assert.AreEqual("private", privInfo.KeyType);
        Assert.AreEqual("PKCS#8", privInfo.Format);
        Assert.AreEqual("public", pubInfo.KeyType);
        Assert.AreEqual("SPKI", pubInfo.Format);
        Assert.AreEqual(2048, pubInfo.KeySizeBits);
        Assert.AreEqual("65537", pubInfo.ExponentDecimal);
        Assert.AreEqual(privInfo.Sha256Fingerprint, pubInfo.Sha256Fingerprint);

        using var rsa = RSA.Create();
        rsa.ImportFromPem(pair.PrivateKeyPem);
        var pkcs1PrivPem = rsa.ExportRSAPrivateKeyPem();
        var pkcs1Info = RsaCryptoService.ParseKey(pkcs1PrivPem);
        Assert.AreEqual("PKCS#1", pkcs1Info.Format);
        Assert.AreEqual(pubInfo.Sha256Fingerprint, pkcs1Info.Sha256Fingerprint);

        var spkiDerB64 = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        var derInfo = RsaCryptoService.ParseKey(spkiDerB64);
        Assert.AreEqual("SPKI", derInfo.Format);
        Assert.AreEqual(pubInfo.Sha256Fingerprint, derInfo.Sha256Fingerprint);
    }

    [TestMethod]
    public void X509_ParseCert_Csr_Pkcs12MetadataOnly_Asn1_And_OfflineChainVerify()
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Build Root CA
        using var rootKey = RSA.Create(2048);
        var rootReq = new CertificateRequest("CN=Pudding Test Root CA, O=Pudding", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 1, critical: true));
        rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        rootReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootReq.PublicKey, critical: false));
        using var rootCert = rootReq.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));

        // 2. Build Leaf cert signed by Root CA with SAN, EKU, SKI, AKI
        using var leafKey = RSA.Create(2048);
        var leafReq = new CertificateRequest("CN=crypto.pudding.local, O=Pudding", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        leafReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("crypto.pudding.local");
        sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
        leafReq.CertificateExtensions.Add(sanBuilder.Build());
        leafReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafReq.PublicKey, false));
        leafReq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(rootCert, includeKeyIdentifier: true, includeIssuerAndSerial: false));

        var csrPem = leafReq.CreateSigningRequestPem();
        var serial = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };
        using var leafPubCert = leafReq.Create(rootCert, now.AddHours(-1), now.AddYears(1), serial);
        using var leafCertWithKey = leafPubCert.CopyWithPrivateKey(leafKey);

        // Test parse_cert (multi-PEM + DER)
        var multiPem = leafPubCert.ExportCertificatePem() + "\n" + rootCert.ExportCertificatePem();
        var parsedMulti = X509Service.ParseCertificates(multiPem);
        Assert.AreEqual(2, parsedMulti.Count);
        Assert.AreEqual("CN=crypto.pudding.local, O=Pudding", parsedMulti[0].Subject);
        Assert.AreEqual("CN=Pudding Test Root CA, O=Pudding", parsedMulti[0].Issuer);
        Assert.AreEqual("0102030405060708", parsedMulti[0].Serial);
        Assert.AreEqual("RSA", parsedMulti[0].PublicKeyAlg);
        Assert.AreEqual(2048, parsedMulti[0].PublicKeyBits);
        Assert.IsTrue(parsedMulti[0].San.Contains("DNS:crypto.pudding.local"));
        Assert.IsTrue(parsedMulti[0].San.Contains("IP:127.0.0.1"));
        Assert.IsNotNull(parsedMulti[0].Ski);
        Assert.IsNotNull(parsedMulti[0].Aki);
        Assert.IsTrue(parsedMulti[1].IsCa);

        var parsedDer = X509Service.ParseCertificates(leafPubCert.RawData);
        Assert.AreEqual(1, parsedDer.Count);
        Assert.AreEqual(parsedMulti[0].Sha256Fingerprint, parsedDer[0].Sha256Fingerprint);

        // Test parse_csr
        var csrSummary = X509Service.ParseCsr(csrPem);
        Assert.IsTrue(csrSummary.SignatureValid);
        Assert.AreEqual("CN=crypto.pudding.local, O=Pudding", csrSummary.Subject);
        Assert.AreEqual("RSA", csrSummary.PublicKeyAlg);
        Assert.AreEqual(2048, csrSummary.PublicKeyBits);
        Assert.IsTrue(csrSummary.San.Contains("DNS:crypto.pudding.local"));

        // Test parse_pkcs12 (metadata ONLY, never exports private key)
        var pfxBytes = leafCertWithKey.Export(X509ContentType.Pkcs12, "test-pass");
        var pfxMeta = X509Service.ParsePkcs12(pfxBytes, "test-pass");
        Assert.IsFalse(pfxMeta.PrivateKeyExported);
        Assert.AreEqual(1, pfxMeta.EntryCount);
        Assert.IsTrue(pfxMeta.Entries[0].HasPrivateKey);
        Assert.AreEqual(parsedMulti[0].Sha256Fingerprint, pfxMeta.Entries[0].Sha256Fingerprint);

        // Test asn1_parse
        var asn1 = X509Service.ParseAsn1(Encoding.ASCII.GetBytes(leafPubCert.ExportCertificatePem()));
        Assert.AreEqual("CERTIFICATE", asn1.PemLabel);
        Assert.IsTrue(asn1.Nodes.Count == 1);
        Assert.AreEqual("SEQUENCE", asn1.Nodes[0].TagName);
        Assert.IsNotNull(asn1.Nodes[0].Children);
        Assert.AreEqual(3, asn1.Nodes[0].Children!.Count); // tbsCertificate, signatureAlgorithm, signatureValue

        // Test offline verify_chain
        var verified = X509Service.VerifyChain(
            leafPubCert.ExportCertificatePem(),
            intermediatePathsOrPems: null,
            rootPathsOrPems: [rootCert.ExportCertificatePem()],
            verificationTimeUtc: now);
        Assert.IsTrue(verified.OfflineOnly);
        Assert.IsTrue(verified.Valid, string.Join("; ", verified.Statuses.Select(s => $"{s.Status}:{s.Information}")));
        Assert.AreEqual(2, verified.ChainLength);

        // Verify with untrusted random root -> must fail
        using var otherKey = RSA.Create(2048);
        using var otherRoot = new CertificateRequest("CN=Untrusted Root", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        var untrusted = X509Service.VerifyChain(
            leafPubCert.ExportCertificatePem(),
            intermediatePathsOrPems: null,
            rootPathsOrPems: [otherRoot.ExportCertificatePem()],
            verificationTimeUtc: now);
        Assert.IsFalse(untrusted.Valid);
    }
}
