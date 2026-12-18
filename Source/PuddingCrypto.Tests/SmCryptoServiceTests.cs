using System.Security.Cryptography;
using System.Text;
using github.hyfree.GM;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
public sealed class SmCryptoServiceTests
{
    // GM/T 0005-2012 Example 1 key & plaintext.
    private const string Gmt0005KeyHex = "0123456789abcdeffedcba9876543210";
    private const string Gmt0005CipherHex = "681edf34d206965e86b3e94f536e4246";

    // Fixed SM2 key pair & precomputed signature under GM/T 0009 default userId "1234567812345678".
    // Private key from GM/T 0003-2012 standard parameter examples.
    private const string FixedSm2PrivateKeyHex = "3945208f7b2144b13f36e38ac6d39f95889393692860b51a42fb81ef4df7c5b8";
    private const string FixedSm2PublicKeyHex =
        "0409f9df311e5421a150dd7d161e4bc5c672179fad1833fc076bb08ff356f35020" +
        "ccea490ce26775a52dc6ea718cc1aa600aed05fbf35e084a6632f6072da9ad13";

    [TestMethod]
    public void Sm4_Ecb_Gmt0005_StandardVector_Matches()
    {
        var key = Convert.FromHexString(Gmt0005KeyHex);
        var plaintext = Convert.FromHexString(Gmt0005KeyHex);

        var encrypted = SmCryptoService.Sm4Encrypt(plaintext, key, Sm4Mode.Ecb, pkcs7Padding: false);
        Assert.AreEqual(Gmt0005CipherHex, Convert.ToHexString(encrypted.Ciphertext).ToLowerInvariant());

        var decrypted = SmCryptoService.Sm4Decrypt(encrypted.Ciphertext, key, Sm4Mode.Ecb, pkcs7Padding: false);
        CollectionAssert.AreEqual(plaintext, decrypted);
    }

    [TestMethod]
    public void Sm4_Cbc_RoundTrip_And_CorruptedPadding_MustFail()
    {
        var key = Convert.FromHexString(Gmt0005KeyHex);
        var iv = Convert.FromHexString("00112233445566778899aabbccddeeff");
        var plaintext = Encoding.UTF8.GetBytes("SM4-CBC padding validation test message!");

        var encrypted = SmCryptoService.Sm4Encrypt(plaintext, key, Sm4Mode.Cbc, iv, pkcs7Padding: true);
        var decrypted = SmCryptoService.Sm4Decrypt(encrypted.Ciphertext, key, Sm4Mode.Cbc, iv, pkcs7Padding: true);
        CollectionAssert.AreEqual(plaintext, decrypted);

        // Cross-check with github.hyfree.GM CBC implementation.
        var gmCipher = new GMService().SM4_Encrypt_CBC(plaintext, key, iv);
        CollectionAssert.AreEqual(gmCipher, encrypted.Ciphertext);

        // Corrupt last byte of ciphertext -> PKCS#7 padding check MUST reject.
        var tampered = (byte[])encrypted.Ciphertext.Clone();
        tampered[^1] ^= 0x01;
        Assert.ThrowsExactly<CryptographicException>(() =>
            SmCryptoService.Sm4Decrypt(tampered, key, Sm4Mode.Cbc, iv, pkcs7Padding: true));
    }

    [TestMethod]
    public void Sm4_Gcm_RoundTrip_And_TagOrAadTampering_MustFail()
    {
        var key = Convert.FromHexString(Gmt0005KeyHex);
        var nonce = Convert.FromHexString("000102030405060708090a0b");
        var aad = Encoding.UTF8.GetBytes("pudding-aad-header");
        var plaintext = Encoding.UTF8.GetBytes("SM4-GCM authenticated encryption payload");

        var encrypted = SmCryptoService.Sm4Encrypt(plaintext, key, Sm4Mode.Gcm, nonce, aad);
        Assert.IsNotNull(encrypted.Tag);
        Assert.AreEqual(16, encrypted.Tag.Length);

        // Decrypt with separate tag
        var decrypted1 = SmCryptoService.Sm4Decrypt(encrypted.Ciphertext, key, Sm4Mode.Gcm, nonce, aad, encrypted.Tag);
        CollectionAssert.AreEqual(plaintext, decrypted1);

        // Decrypt with appended tag
        var decrypted2 = SmCryptoService.Sm4Decrypt(encrypted.CiphertextWithTag, key, Sm4Mode.Gcm, nonce, aad);
        CollectionAssert.AreEqual(plaintext, decrypted2);

        // Tamper tag 1 bit -> MUST throw CryptographicException
        var badTag = (byte[])encrypted.Tag.Clone();
        badTag[0] ^= 0x80;
        Assert.ThrowsExactly<CryptographicException>(() =>
            SmCryptoService.Sm4Decrypt(encrypted.Ciphertext, key, Sm4Mode.Gcm, nonce, aad, badTag));

        // Tamper ciphertext 1 bit -> MUST throw CryptographicException
        var badCipher = (byte[])encrypted.Ciphertext.Clone();
        badCipher[0] ^= 0x01;
        Assert.ThrowsExactly<CryptographicException>(() =>
            SmCryptoService.Sm4Decrypt(badCipher, key, Sm4Mode.Gcm, nonce, aad, encrypted.Tag));

        // Wrong AAD -> MUST throw CryptographicException
        Assert.ThrowsExactly<CryptographicException>(() =>
            SmCryptoService.Sm4Decrypt(encrypted.Ciphertext, key, Sm4Mode.Gcm, nonce, Encoding.UTF8.GetBytes("wrong-aad"), encrypted.Tag));
    }

    [TestMethod]
    public void Sm2_Gmt0003_PublicKeyDerivation_And_DefaultUserId_Z_Vector_Match()
    {
        // Verify public key derivation from GM/T 0003 private key.
        var derivedPub = SmCryptoService.DeriveSm2PublicKey(Convert.FromHexString(FixedSm2PrivateKeyHex));
        Assert.AreEqual(FixedSm2PublicKeyHex, Convert.ToHexString(derivedPub).ToLowerInvariant());

        // Verify Z_A with explicit GM/T 0003 Appendix A userId "ALICE123@YAHOO.COM" (31323334... is GM/T 0009 default).
        var aliceId = Encoding.ASCII.GetBytes("ALICE123@YAHOO.COM");
        var zAlice = SmCryptoService.ComputeSm2Z(derivedPub, aliceId);
        // Cross-check against github.hyfree.GM Preprocessing1 formula.
        var gmZAlice = new GMService().Preprocessing1(derivedPub, aliceId);
        CollectionAssert.AreEqual(gmZAlice, zAlice);

        // Verify default userId ("1234567812345678") Z_A matches GM/T 0009 explicitly.
        var zDefault = SmCryptoService.ComputeSm2Z(derivedPub, userId: null);
        var zExplicitDefault = SmCryptoService.ComputeSm2Z(derivedPub, Encoding.ASCII.GetBytes("1234567812345678"));
        CollectionAssert.AreEqual(zExplicitDefault, zDefault,
            "Default SM2 userId must be GM/T 0009 '1234567812345678'.");

        // Verify signing with default userId verifies under explicit GM/T 0009 userId "1234567812345678".
        var msg = Encoding.UTF8.GetBytes("message digest");
        var eDefault = SmCryptoService.ComputeSm2E(derivedPub, msg, userId: null);
        var eExpected = DigestService.Hash("sm3", [.. zExplicitDefault, .. msg]);
        CollectionAssert.AreEqual(eExpected, eDefault, "e = SM3(Z_A || M) must match explicit default userId.");

        var sigDefault = SmCryptoService.Sm2Sign(msg, FixedSm2PrivateKeyHex, userId: null, Sm2SignatureFormat.Der);
        Assert.IsTrue(
            SmCryptoService.Sm2Verify(msg, sigDefault, FixedSm2PublicKeyHex, Encoding.ASCII.GetBytes("1234567812345678"), Sm2SignatureFormat.Der),
            "Signature created with default userId must verify against explicit GM/T 0009 userId '1234567812345678'.");

        // And cross-verify with github.hyfree.GM's GMService (which hardcodes 1234567812345678).
        var rawSig = SmCryptoService.ConvertSm2SignatureDerToRaw(sigDefault);
        Assert.IsTrue(
            new GMService().SM2VerifySign(msg, rawSig, derivedPub, userId: null!),
            "Signature created with default userId must verify against github.hyfree.GM default userId.");
    }

    [TestMethod]
    public void Sm2_SignVerify_RawAndDer_Interchangeable_And_BitFlip_Fails()
    {
        var pair = SmCryptoService.GenerateSm2KeyPair(includePem: true);
        Assert.AreEqual(64, pair.PrivateKeyHex.Length);
        Assert.AreEqual(130, pair.PublicKeyHex.Length);
        Assert.IsTrue(pair.PublicKeyHex.StartsWith("04", StringComparison.Ordinal));
        Assert.IsNotNull(pair.PrivateKeyPem);
        Assert.IsNotNull(pair.PublicKeyPem);

        var msg = Encoding.UTF8.GetBytes("SM2 sign & verify round-trip payload");

        // Sign as DER with PEM private key, verify as DER and converted Raw with hex public key.
        var derSig = SmCryptoService.Sm2Sign(msg, pair.PrivateKeyPem, format: Sm2SignatureFormat.Der);
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, derSig, pair.PublicKeyHex, format: Sm2SignatureFormat.Der));
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, derSig, pair.PublicKeyPem)); // auto-detect

        var rawFromDer = SmCryptoService.ConvertSm2SignatureDerToRaw(derSig);
        Assert.AreEqual(64, rawFromDer.Length);
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, rawFromDer, pair.PublicKeyHex, format: Sm2SignatureFormat.Raw));
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, rawFromDer, pair.PublicKeyHex)); // auto-detect

        // Sign as Raw directly
        var rawSig = SmCryptoService.Sm2Sign(msg, pair.PrivateKeyHex, format: Sm2SignatureFormat.Raw);
        Assert.AreEqual(64, rawSig.Length);
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, rawSig, pair.PublicKeyPem, format: Sm2SignatureFormat.Raw));

        // SEC1 PEM format conversion & round-trip parsing
        var sec1Pem = SmCryptoService.ExportSm2PrivateKeySec1Pem(Convert.FromHexString(pair.PrivateKeyHex));
        StringAssert.Contains(sec1Pem, "BEGIN EC PRIVATE KEY");
        Assert.AreEqual(pair.PrivateKeyHex, Convert.ToHexString(SmCryptoService.ParseSm2PrivateKey(sec1Pem)).ToLowerInvariant());
        var sec1Sig = SmCryptoService.Sm2Sign(msg, sec1Pem);
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, sec1Sig, pair.PublicKeyPem));

        // Flip 1 bit in message -> must fail
        var tamperedMsg = (byte[])msg.Clone();
        tamperedMsg[0] ^= 0x01;
        Assert.IsFalse(SmCryptoService.Sm2Verify(tamperedMsg, derSig, pair.PublicKeyHex));

        // Flip 1 bit in signature -> must fail
        var tamperedSig = (byte[])rawSig.Clone();
        tamperedSig[^1] ^= 0x01;
        Assert.IsFalse(SmCryptoService.Sm2Verify(msg, tamperedSig, pair.PublicKeyHex, format: Sm2SignatureFormat.Raw));

        // Wrong userId -> must fail
        Assert.IsFalse(SmCryptoService.Sm2Verify(msg, derSig, pair.PublicKeyHex, Encoding.ASCII.GetBytes("1234567812345679")));
    }

    [TestMethod]
    public void Sm2_EncryptDecrypt_C1C3C2_C1C2C3_And_Der_RoundTrip()
    {
        var pair = SmCryptoService.GenerateSm2KeyPair(includePem: true);
        var plaintext = Encoding.UTF8.GetBytes("Hello SM2 encryption!");

        // C1C3C2 (GM/T standard)
        var ct132 = SmCryptoService.Sm2Encrypt(plaintext, pair.PublicKeyHex, Sm2CipherOrder.C1C3C2);
        var pt132 = SmCryptoService.Sm2Decrypt(ct132, pair.PrivateKeyPem!, Sm2CipherOrder.C1C3C2);
        CollectionAssert.AreEqual(plaintext, pt132);

        // C1C2C3 (legacy)
        var ct123 = SmCryptoService.Sm2Encrypt(plaintext, pair.PublicKeyPem!, Sm2CipherOrder.C1C2C3);
        var pt123 = SmCryptoService.Sm2Decrypt(ct123, pair.PrivateKeyHex, Sm2CipherOrder.C1C2C3);
        CollectionAssert.AreEqual(plaintext, pt123);

        // ASN.1 DER (OpenSSL compatible)
        var ctDer = SmCryptoService.Sm2Encrypt(plaintext, pair.PublicKeyPem!, Sm2CipherOrder.C1C3C2, asn1Der: true);
        Assert.AreEqual((byte)0x30, ctDer[0]);
        var ptDer = SmCryptoService.Sm2Decrypt(ctDer, pair.PrivateKeyHex);
        CollectionAssert.AreEqual(plaintext, ptDer);

        // Flip 1 bit in ciphertext -> C3 integrity check must fail
        var badCt = (byte[])ct132.Clone();
        badCt[^1] ^= 0x01;
        Assert.ThrowsExactly<CryptographicException>(() =>
            SmCryptoService.Sm2Decrypt(badCt, pair.PrivateKeyHex, Sm2CipherOrder.C1C3C2));
    }
}
