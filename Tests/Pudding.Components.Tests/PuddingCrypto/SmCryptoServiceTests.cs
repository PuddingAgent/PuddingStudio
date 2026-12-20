using System.Security.Cryptography;
using System.Text;
using github.hyfree.GM;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Math;
using PuddingCrypto;

namespace PuddingCrypto.Tests;

[TestClass]
[TestCategory("Component.PuddingCrypto")]
[TestCategory("Domain.Foundation")]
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

    // Independently computed sm2p256v1 signature for FixedSm2PrivateKeyHex over fixed precomputed e
    // with k = 59276e27d506861a16680f3ad9c02dccef3cc1fa3cdbe4ce6d54b80deac1bc21:
    // r = (e + x1) mod n, s = (1 + d)^-1 * (k - r*d) mod n.
    private const string FixedPrecomputedEHex = "b524f552cd82b8b028476e005c377fb19a87e6fc682d48bb5d42e3d9b9effe76";
    private const string FixedPrecomputedRHex = "ba10f1c45c0fd0488a4ba026eaaf7e67dbe615da763484caaca6f2a6e80498e9";
    private const string FixedPrecomputedSHex = "ae959ed56c3a95dd21b0e84f9a80ed324a7395f630030647f55b63ea15cd1ef3";
    private const string Sm2OrderNHex = "fffffffeffffffffffffffffffffffff7203df6b21c6052b53bbf40939d54123";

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

    [TestMethod]
    public void Sm2_PrecomputedE_FixedVector_Verifies_And_BitFlip_Fails()
    {
        var e = Convert.FromHexString(FixedPrecomputedEHex);
        var rawSig = Convert.FromHexString(FixedPrecomputedRHex + FixedPrecomputedSHex);
        var derSig = SmCryptoService.ConvertSm2SignatureRawToDer(rawSig);

        // Known fixed (r, s, e) must verify directly without Z_A or SM3 hashing.
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(e, rawSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(e, rawSig, FixedSm2PublicKeyHex));
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(e, derSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));
        Assert.IsTrue(SmCryptoService.Sm2Verify(e, derSig, FixedSm2PublicKeyHex, inputIsE: true));

        // Flipping 1 bit in e must fail verification.
        var flippedFirst = (byte[])e.Clone();
        flippedFirst[0] ^= 0x01;
        Assert.IsFalse(SmCryptoService.Sm2VerifyE(flippedFirst, rawSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));

        var flippedLast = (byte[])e.Clone();
        flippedLast[^1] ^= 0x80;
        Assert.IsFalse(SmCryptoService.Sm2VerifyE(flippedLast, derSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));

        // Default inputIsE=false hashes Z_A || input, so passing raw e bytes must NOT verify.
        Assert.IsFalse(SmCryptoService.Sm2Verify(e, rawSig, FixedSm2PublicKeyHex, format: Sm2SignatureFormat.Raw));
    }

    [TestMethod]
    public void Sm2_PrecomputedE_Shares_ComputeSm2E_Pipeline_And_RoundTrips()
    {
        var pubBytes = Convert.FromHexString(FixedSm2PublicKeyHex);
        var msg = Encoding.UTF8.GetBytes("shared-e-pipeline-verification-message");
        var customUserId = Encoding.ASCII.GetBytes("CUSTOM_USER_ID_01");

        // Standard Sm2Sign (default userId) <-> Sm2VerifyE(ComputeSm2E(...))
        var stdSigDefault = SmCryptoService.Sm2Sign(msg, FixedSm2PrivateKeyHex, userId: null, Sm2SignatureFormat.Raw);
        var eDefault = SmCryptoService.ComputeSm2E(pubBytes, msg, userId: null);
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(eDefault, stdSigDefault, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));

        // Standard Sm2Sign (custom userId) <-> Sm2VerifyE(ComputeSm2E(..., customUserId))
        var stdSigCustom = SmCryptoService.Sm2Sign(msg, FixedSm2PrivateKeyHex, customUserId, Sm2SignatureFormat.Der);
        var eCustom = SmCryptoService.ComputeSm2E(pubBytes, msg, customUserId);
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(eCustom, stdSigCustom, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));
        Assert.IsFalse(SmCryptoService.Sm2VerifyE(eDefault, stdSigCustom, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));

        // Sm2SignE(ComputeSm2E(...)) <-> Standard Sm2Verify(msg, ...)
        var eSig = SmCryptoService.Sm2SignE(eCustom, FixedSm2PrivateKeyHex, Sm2SignatureFormat.Der);
        Assert.IsTrue(SmCryptoService.Sm2Verify(msg, eSig, FixedSm2PublicKeyHex, customUserId, Sm2SignatureFormat.Der));
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(eCustom, eSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));

        // Direct sign & verify over arbitrary 32-byte e without Z_A
        var arbitraryE = Convert.FromHexString("0123456789abcdef00112233445566778899aabbccddeefffe01dc23ba459876");
        var rawSigE = SmCryptoService.Sm2SignE(arbitraryE, FixedSm2PrivateKeyHex, Sm2SignatureFormat.Raw);
        Assert.AreEqual(64, rawSigE.Length);
        Assert.IsTrue(SmCryptoService.Sm2VerifyE(arbitraryE, rawSigE, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));

        var badArbitraryE = (byte[])arbitraryE.Clone();
        badArbitraryE[15] ^= 0x04;
        Assert.IsFalse(SmCryptoService.Sm2VerifyE(badArbitraryE, rawSigE, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));
        Assert.IsFalse(SmCryptoService.Sm2Verify(arbitraryE, rawSigE, FixedSm2PublicKeyHex, format: Sm2SignatureFormat.Raw));
    }

    [TestMethod]
    public void Sm2_PrecomputedE_Validates_DigestLength_And_ScalarRange_WithClearErrors()
    {
        var validE = Convert.FromHexString(FixedPrecomputedEHex);
        var validRawSig = Convert.FromHexString(FixedPrecomputedRHex + FixedPrecomputedSHex);

        // len(e) != 32 must fail with clear error message for both sign and verify.
        foreach (var badLen in new[] { 0, 31, 33 })
        {
            var badE = new byte[badLen];
            var signEx = Assert.ThrowsExactly<ArgumentException>(() =>
                SmCryptoService.Sm2SignE(badE, FixedSm2PrivateKeyHex));
            StringAssert.Contains(signEx.Message, "32 bytes");

            var verifyEx = Assert.ThrowsExactly<ArgumentException>(() =>
                SmCryptoService.Sm2VerifyE(badE, validRawSig, FixedSm2PublicKeyHex));
            StringAssert.Contains(verifyEx.Message, "32 bytes");
        }

        // Empty signature in inputIsE=true throws; default inputIsE=false still returns false.
        Assert.ThrowsExactly<ArgumentException>(() =>
            SmCryptoService.Sm2VerifyE(validE, [], FixedSm2PublicKeyHex));
        Assert.IsFalse(SmCryptoService.Sm2Verify(validE, [], FixedSm2PublicKeyHex));

        // Raw signature range validation: 1 <= r < n and 1 <= s < n.
        var zero32 = new string('0', 64);
        var orderNPlusOneHex = "fffffffeffffffffffffffffffffffff7203df6b21c6052b53bbf40939d54124";

        foreach (var badR in new[] { zero32, Sm2OrderNHex, orderNPlusOneHex })
        {
            var badSig = Convert.FromHexString(badR + FixedPrecomputedSHex);
            var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
                SmCryptoService.Sm2VerifyE(validE, badSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));
            StringAssert.Contains(ex.Message, "1 <= r < n");

            // Default inputIsE=false path keeps returning false without throwing.
            Assert.IsFalse(SmCryptoService.Sm2Verify(validE, badSig, FixedSm2PublicKeyHex, format: Sm2SignatureFormat.Raw));
        }

        foreach (var badS in new[] { zero32, Sm2OrderNHex, orderNPlusOneHex })
        {
            var badSig = Convert.FromHexString(FixedPrecomputedRHex + badS);
            var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
                SmCryptoService.Sm2VerifyE(validE, badSig, FixedSm2PublicKeyHex, Sm2SignatureFormat.Raw));
            StringAssert.Contains(ex.Message, "1 <= s < n");

            Assert.IsFalse(SmCryptoService.Sm2Verify(validE, badSig, FixedSm2PublicKeyHex, format: Sm2SignatureFormat.Raw));
        }

        // DER signature range validation (0, negative, >= n).
        var validR = new BigInteger(1, Convert.FromHexString(FixedPrecomputedRHex));
        var validS = new BigInteger(1, Convert.FromHexString(FixedPrecomputedSHex));
        var orderN = new BigInteger(1, Convert.FromHexString(Sm2OrderNHex));

        foreach (var badRInt in new[] { BigInteger.Zero, BigInteger.ValueOf(-1), orderN })
        {
            var badDer = new DerSequence(new DerInteger(badRInt), new DerInteger(validS)).GetDerEncoded();
            var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
                SmCryptoService.Sm2VerifyE(validE, badDer, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));
            StringAssert.Contains(ex.Message, "1 <= r < n");
        }

        foreach (var badSInt in new[] { BigInteger.Zero, BigInteger.ValueOf(-1), orderN })
        {
            var badDer = new DerSequence(new DerInteger(validR), new DerInteger(badSInt)).GetDerEncoded();
            var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
                SmCryptoService.Sm2VerifyE(validE, badDer, FixedSm2PublicKeyHex, Sm2SignatureFormat.Der));
            StringAssert.Contains(ex.Message, "1 <= s < n");
        }
    }
}
