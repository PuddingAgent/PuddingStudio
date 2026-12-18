using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Paddings;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using Org.BouncyCastle.X509;

namespace PuddingCrypto;

public enum Sm2SignatureFormat
{
    Raw,
    Der,
}

public enum Sm2CipherOrder
{
    C1C3C2,
    C1C2C3,
}

public enum Sm4Mode
{
    Ecb,
    Cbc,
    Gcm,
}

/// <summary>
/// Chinese national cryptographic algorithms (GM/T): SM2, SM3, SM4.
/// </summary>
public static class SmCryptoService
{
    /// <summary>Default SM2 user identifier per GM/T 0009-2012 ("1234567812345678").</summary>
    public const string DefaultSm2UserId = "1234567812345678";

    private const int Sm2DigestSize = 32;
    private const int Sm4KeySize = 16;
    private const int Sm4BlockSize = 16;
    private const int Sm4GcmNonceSize = 12;
    private const int Sm4GcmTagSize = 16;

    private static readonly X9ECParameters Sm2Curve = GMNamedCurves.GetByName("sm2p256v1");
    private static readonly ECNamedDomainParameters Sm2Domain = new(
        GMObjectIdentifiers.sm2p256v1,
        Sm2Curve.Curve,
        Sm2Curve.G,
        Sm2Curve.N,
        Sm2Curve.H,
        Sm2Curve.GetSeed());

    private static byte[] GetEffectiveUserId(byte[]? userId)
        => userId is { Length: > 0 } ? userId : Encoding.ASCII.GetBytes(DefaultSm2UserId);

    // -------------------------------------------------------------------------
    // SM2 Key Management & Format Conversion
    // -------------------------------------------------------------------------

    public static Sm2KeyPairResult GenerateSm2KeyPair(bool includePem = true)
    {
        var generator = new ECKeyPairGenerator("EC");
        generator.Init(new ECKeyGenerationParameters(Sm2Domain, new SecureRandom()));
        var pair = generator.GenerateKeyPair();

        var priv = (ECPrivateKeyParameters)pair.Private;
        var pub = (ECPublicKeyParameters)pair.Public;

        byte[] privBytes = BigIntegers.AsUnsignedByteArray(32, priv.D);
        byte[] pubBytes = pub.Q.Normalize().GetEncoded(compressed: false);

        string? privPem = includePem ? ExportSm2PrivateKeyPem(privBytes) : null;
        string? pubPem = includePem ? ExportSm2PublicKeyPem(pubBytes) : null;

        return new Sm2KeyPairResult(
            PrivateKeyHex: Convert.ToHexString(privBytes).ToLowerInvariant(),
            PublicKeyHex: Convert.ToHexString(pubBytes).ToLowerInvariant(),
            PrivateKeyPem: privPem,
            PublicKeyPem: pubPem);
    }

    public static byte[] DeriveSm2PublicKey(byte[] privateKeyBytes)
    {
        var d = ParseScalar(privateKeyBytes);
        var q = Sm2Domain.G.Multiply(d).Normalize();
        return q.GetEncoded(compressed: false);
    }

    public static string ExportSm2PrivateKeyPem(byte[] privateKeyBytes)
    {
        var d = ParseScalar(privateKeyBytes);
        var privParam = new ECPrivateKeyParameters("EC", d, Sm2Domain);
        var pkcs8 = PrivateKeyInfoFactory.CreatePrivateKeyInfo(privParam);
        return WritePem("PRIVATE KEY", pkcs8.GetEncoded());
    }

    public static string ExportSm2PrivateKeySec1Pem(byte[] privateKeyBytes)
    {
        var d = ParseScalar(privateKeyBytes);
        var pubPoint = Sm2Domain.G.Multiply(d).Normalize().GetEncoded(compressed: false);
        var ecStructure = new ECPrivateKeyStructure(
            256,
            d,
            new DerBitString(pubPoint),
            GMObjectIdentifiers.sm2p256v1);
        return WritePem("EC PRIVATE KEY", ecStructure.GetDerEncoded());
    }

    public static string ExportSm2PublicKeyPem(byte[] publicKeyBytes)
    {
        var pubParam = BuildPublicKeyParameters(publicKeyBytes);
        var spki = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pubParam);
        return WritePem("PUBLIC KEY", spki.GetEncoded());
    }

    public static byte[] ParseSm2PrivateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("SM2 private key is required.", nameof(key));

        var trimmed = key.Trim();
        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            var span = trimmed.AsSpan();
            while (PemEncoding.TryFind(span, out var fields))
            {
                var label = span[fields.Label].ToString();
                var der = Convert.FromBase64String(span[fields.Base64Data].ToString());
                span = span[fields.Location.End..];

                if (label.Equals("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
                {
                    var pki = PrivateKeyInfo.GetInstance(der);
                    var ecPriv = ParseEcPrivateFromPrivateKeyInfo(pki);
                    return BigIntegers.AsUnsignedByteArray(32, ecPriv.D);
                }

                if (label.Equals("EC PRIVATE KEY", StringComparison.OrdinalIgnoreCase) ||
                    label.Equals("SM2 PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
                {
                    var ecStruct = ECPrivateKeyStructure.GetInstance(Asn1Object.FromByteArray(der));
                    return BigIntegers.AsUnsignedByteArray(32, ecStruct.GetKey());
                }
            }

            throw new FormatException("Unable to parse SM2 private key PEM (expected PKCS#8 PRIVATE KEY or SEC1 EC PRIVATE KEY).");
        }

        var raw = EncodingService.DecodeHex(trimmed);
        var d = ParseScalar(raw);
        return BigIntegers.AsUnsignedByteArray(32, d);
    }

    public static byte[] ParseSm2PublicKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("SM2 public key is required.", nameof(key));

        var trimmed = key.Trim();
        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            using var reader = new StringReader(trimmed);
            var pemReader = new PemReader(reader);
            var obj = pemReader.ReadObject()
                ?? throw new FormatException("Unable to parse SM2 public key PEM.");

            ECPublicKeyParameters ecPub = obj switch
            {
                ECPublicKeyParameters p => p,
                AsymmetricCipherKeyPair kp when kp.Public is ECPublicKeyParameters p => p,
                SubjectPublicKeyInfo spki => (ECPublicKeyParameters)PublicKeyFactory.CreateKey(spki),
                _ => throw new FormatException($"Unsupported PEM object type for SM2 public key: {obj.GetType().Name}."),
            };

            return ecPub.Q.Normalize().GetEncoded(compressed: false);
        }

        var raw = EncodingService.DecodeHex(trimmed);
        return NormalizeUncompressedPublicKey(raw);
    }

    private static ECPrivateKeyParameters ParseEcPrivateFromPrivateKeyInfo(PrivateKeyInfo pki)
    {
        var key = PrivateKeyFactory.CreateKey(pki);
        if (key is ECPrivateKeyParameters ec)
            return ec;

        var ecStructure = ECPrivateKeyStructure.GetInstance(pki.ParsePrivateKey());
        return new ECPrivateKeyParameters("EC", ecStructure.GetKey(), Sm2Domain);
    }

    // -------------------------------------------------------------------------
    // SM2 Z / E / Sign / Verify
    // -------------------------------------------------------------------------

    /// <summary>Computes GM/T 0003-2012 preprocessing hash Z_A = SM3(ENTL || ID || a || b || xG || yG || xA || yA).</summary>
    public static byte[] ComputeSm2Z(byte[] publicKeyBytes, byte[]? userId = null)
    {
        var pub = NormalizeUncompressedPublicKey(publicKeyBytes);
        var id = GetEffectiveUserId(userId);
        int entl = id.Length * 8;
        if (entl > ushort.MaxValue)
            throw new ArgumentException("SM2 userId is too long.", nameof(userId));

        var sm3 = new SM3Digest();
        sm3.Update((byte)((entl >> 8) & 0xFF));
        sm3.Update((byte)(entl & 0xFF));
        sm3.BlockUpdate(id, 0, id.Length);

        var a = BigIntegers.AsUnsignedByteArray(32, Sm2Domain.Curve.A.ToBigInteger());
        var b = BigIntegers.AsUnsignedByteArray(32, Sm2Domain.Curve.B.ToBigInteger());
        var gx = BigIntegers.AsUnsignedByteArray(32, Sm2Domain.G.AffineXCoord.ToBigInteger());
        var gy = BigIntegers.AsUnsignedByteArray(32, Sm2Domain.G.AffineYCoord.ToBigInteger());

        sm3.BlockUpdate(a, 0, 32);
        sm3.BlockUpdate(b, 0, 32);
        sm3.BlockUpdate(gx, 0, 32);
        sm3.BlockUpdate(gy, 0, 32);
        sm3.BlockUpdate(pub, 1, 64);

        var z = new byte[32];
        sm3.DoFinal(z, 0);
        return z;
    }

    /// <summary>Computes GM/T 0003-2012 e = SM3(Z_A || M).</summary>
    public static byte[] ComputeSm2E(byte[] publicKeyBytes, byte[] message, byte[]? userId = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ComputeSm2EFromZ(ComputeSm2Z(publicKeyBytes, userId), message);
    }

    internal static byte[] ComputeSm2EFromZ(byte[] z, byte[] message)
    {
        var sm3 = new SM3Digest();
        sm3.BlockUpdate(z, 0, z.Length);
        sm3.BlockUpdate(message, 0, message.Length);
        var e = new byte[32];
        sm3.DoFinal(e, 0);
        return e;
    }

    public static byte[] Sm2Sign(
        byte[] message,
        string privateKey,
        byte[]? userId = null,
        Sm2SignatureFormat format = Sm2SignatureFormat.Der,
        bool inputIsE = false)
    {
        ArgumentNullException.ThrowIfNull(message);
        var privBytes = ParseSm2PrivateKey(privateKey);
        var d = ParseScalar(privBytes);

        byte[] e;
        if (inputIsE)
        {
            ValidateSm2Digest(message, nameof(message));
            e = message;
        }
        else
        {
            var pubBytes = Sm2Domain.G.Multiply(d).Normalize().GetEncoded(compressed: false);
            e = ComputeSm2E(pubBytes, message, userId);
        }

        return Sm2SignDigestCore(e, d, format);
    }

    /// <summary>Signs a precomputed 32-byte SM2 digest e directly without computing Z_A or re-hashing.</summary>
    public static byte[] Sm2SignE(
        byte[] e,
        string privateKey,
        Sm2SignatureFormat format = Sm2SignatureFormat.Der)
        => Sm2Sign(e, privateKey, userId: null, format: format, inputIsE: true);

    public static bool Sm2Verify(
        byte[] message,
        byte[] signature,
        string publicKey,
        byte[]? userId = null,
        Sm2SignatureFormat? format = null,
        bool inputIsE = false)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signature);

        if (inputIsE)
            ValidateSm2Digest(message, nameof(message));

        if (signature.Length == 0)
        {
            if (inputIsE)
                throw new ArgumentException("SM2 signature cannot be empty.", nameof(signature));
            return false;
        }

        var pubBytes = ParseSm2PublicKey(publicKey);
        var pubParam = BuildPublicKeyParameters(pubBytes);

        BigInteger r, s;
        if (inputIsE)
        {
            (r, s) = DecodeAndValidateSm2Signature(signature, format);
        }
        else
        {
            try
            {
                (r, s) = DecodeAndValidateSm2Signature(signature, format);
            }
            catch
            {
                return false;
            }
        }

        byte[] e = inputIsE
            ? message
            : ComputeSm2E(pubBytes, message, userId);

        return VerifySm2DigestEquation(e, r, s, pubParam);
    }

    /// <summary>Verifies an SM2 signature against a precomputed 32-byte digest e directly without computing Z_A or re-hashing.</summary>
    public static bool Sm2VerifyE(
        byte[] e,
        byte[] signature,
        string publicKey,
        Sm2SignatureFormat? format = null)
        => Sm2Verify(e, signature, publicKey, userId: null, format: format, inputIsE: true);

    private static byte[] Sm2SignDigestCore(byte[] e, BigInteger d, Sm2SignatureFormat format)
    {
        ValidateSm2Digest(e);
        var n = Sm2Domain.N;
        var dPlusOne = d.Add(BigInteger.One).Mod(n);
        if (dPlusOne.SignValue == 0)
            throw new ArgumentException("SM2 private key scalar must satisfy 1 <= d <= n-2 for signing.");

        var dInv = dPlusOne.ModInverse(n);
        var eInt = new BigInteger(1, e);
        var nMinusOne = n.Subtract(BigInteger.One);
        var random = new SecureRandom();

        BigInteger r, s;
        while (true)
        {
            var k = BigIntegers.CreateRandomInRange(BigInteger.One, nMinusOne, random);
            var x1 = Sm2Domain.G.Multiply(k).Normalize().AffineXCoord.ToBigInteger();
            r = eInt.Add(x1).Mod(n);
            if (r.SignValue == 0 || r.Add(k).Equals(n))
                continue;

            s = dInv.Multiply(k.Subtract(r.Multiply(d))).Mod(n);
            if (s.SignValue != 0)
                break;
        }

        if (format == Sm2SignatureFormat.Der)
            return StandardDsaEncoding.Instance.Encode(n, r, s);

        var raw = new byte[64];
        var rBytes = BigIntegers.AsUnsignedByteArray(32, r);
        var sBytes = BigIntegers.AsUnsignedByteArray(32, s);
        Buffer.BlockCopy(rBytes, 0, raw, 0, 32);
        Buffer.BlockCopy(sBytes, 0, raw, 32, 32);
        return raw;
    }

    private static (BigInteger R, BigInteger S) DecodeAndValidateSm2Signature(
        byte[] signature,
        Sm2SignatureFormat? format)
    {
        if (signature.Length == 0)
            throw new ArgumentException("SM2 signature cannot be empty.", nameof(signature));

        var effectiveFormat = format ?? DetectSignatureFormat(signature);
        BigInteger r, s;
        if (effectiveFormat == Sm2SignatureFormat.Raw)
        {
            if (signature.Length != 64)
                throw new FormatException($"Raw SM2 signature must be exactly 64 bytes (r || s), got {signature.Length} bytes.");

            r = new BigInteger(1, signature, 0, 32);
            s = new BigInteger(1, signature, 32, 32);
        }
        else
        {
            Asn1Object obj;
            try
            {
                obj = Asn1Object.FromByteArray(signature);
            }
            catch (Exception ex)
            {
                throw new FormatException("Invalid DER SM2 signature: malformed ASN.1 encoding.", ex);
            }

            if (obj is not Asn1Sequence seq || seq.Count != 2 || seq[0] is not DerInteger rInt || seq[1] is not DerInteger sInt)
                throw new FormatException("Invalid DER SM2 signature: expected an ASN.1 sequence of 2 integers (r, s).");

            if (!Arrays.AreEqual(seq.GetDerEncoded(), signature))
                throw new FormatException("Invalid DER SM2 signature: non-canonical ASN.1 DER encoding.");

            r = rInt.Value;
            s = sInt.Value;
        }

        var n = Sm2Domain.N;
        if (r.CompareTo(BigInteger.One) < 0 || r.CompareTo(n) >= 0)
            throw new ArgumentOutOfRangeException(nameof(signature), "Invalid SM2 signature: r must satisfy 1 <= r < n.");
        if (s.CompareTo(BigInteger.One) < 0 || s.CompareTo(n) >= 0)
            throw new ArgumentOutOfRangeException(nameof(signature), "Invalid SM2 signature: s must satisfy 1 <= s < n.");

        return (r, s);
    }

    private static bool VerifySm2DigestEquation(
        byte[] e,
        BigInteger r,
        BigInteger s,
        ECPublicKeyParameters pubParam)
    {
        var n = Sm2Domain.N;
        var t = r.Add(s).Mod(n);
        if (t.SignValue == 0)
            return false;

        var point = ECAlgorithms.SumOfTwoMultiplies(Sm2Domain.G, s, pubParam.Q, t).Normalize();
        if (point.IsInfinity)
            return false;

        var x1 = point.AffineXCoord.ToBigInteger();
        var eInt = new BigInteger(1, e);
        var computedR = eInt.Add(x1).Mod(n);
        return computedR.Equals(r);
    }

    private static void ValidateSm2Digest(byte[] e, string paramName = "e")
    {
        ArgumentNullException.ThrowIfNull(e, paramName);
        if (e.Length != Sm2DigestSize)
            throw new ArgumentException($"SM2 precomputed digest 'e' must be exactly {Sm2DigestSize} bytes (got {e.Length} bytes).", paramName);
    }

    public static byte[] ConvertSm2SignatureDerToRaw(byte[] derSignature)
    {
        var seq = Asn1Sequence.GetInstance(derSignature);
        if (seq.Count != 2)
            throw new FormatException("Invalid DER SM2 signature: expected 2 ASN.1 integers.");

        var r = DerInteger.GetInstance(seq[0]).PositiveValue;
        var s = DerInteger.GetInstance(seq[1]).PositiveValue;

        var raw = new byte[64];
        var rBytes = BigIntegers.AsUnsignedByteArray(32, r);
        var sBytes = BigIntegers.AsUnsignedByteArray(32, s);
        Buffer.BlockCopy(rBytes, 0, raw, 0, 32);
        Buffer.BlockCopy(sBytes, 0, raw, 32, 32);
        return raw;
    }

    public static byte[] ConvertSm2SignatureRawToDer(byte[] rawSignature)
    {
        if (rawSignature.Length != 64)
            throw new FormatException("Raw SM2 signature must be exactly 64 bytes (r || s).");

        var r = new BigInteger(1, rawSignature, 0, 32);
        var s = new BigInteger(1, rawSignature, 32, 32);
        return new DerSequence(new DerInteger(r), new DerInteger(s)).GetDerEncoded();
    }

    private static Sm2SignatureFormat DetectSignatureFormat(byte[] signature)
    {
        if (signature.Length == 64 && signature[0] != 0x30)
            return Sm2SignatureFormat.Raw;

        if (signature.Length >= 8 && signature[0] == 0x30)
        {
            try
            {
                var obj = Asn1Object.FromByteArray(signature);
                if (obj is Asn1Sequence { Count: 2 })
                    return Sm2SignatureFormat.Der;
            }
            catch
            {
                // Fall through if not valid DER.
            }
        }

        if (signature.Length == 64)
            return Sm2SignatureFormat.Raw;

        return Sm2SignatureFormat.Der;
    }

    // -------------------------------------------------------------------------
    // SM2 Encrypt / Decrypt (C1C3C2, C1C2C3, and ASN.1 DER for OpenSSL interop)
    // -------------------------------------------------------------------------

    public static byte[] Sm2Encrypt(
        byte[] plaintext,
        string publicKey,
        Sm2CipherOrder order = Sm2CipherOrder.C1C3C2,
        bool asn1Der = false)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (plaintext.Length == 0)
            throw new ArgumentException("SM2 plaintext cannot be empty.", nameof(plaintext));

        var pubBytes = ParseSm2PublicKey(publicKey);
        var pubParam = BuildPublicKeyParameters(pubBytes);
        var bcMode = asn1Der || order == Sm2CipherOrder.C1C3C2
            ? SM2Engine.Mode.C1C3C2
            : SM2Engine.Mode.C1C2C3;

        var engine = new SM2Engine(new SM3Digest(), bcMode);
        engine.Init(true, new ParametersWithRandom(pubParam, new SecureRandom()));
        var cipher = engine.ProcessBlock(plaintext, 0, plaintext.Length);

        return asn1Der ? EncodeSm2CipherC1C3C2ToDer(cipher) : cipher;
    }

    public static byte[] Sm2Decrypt(
        byte[] ciphertext,
        string privateKey,
        Sm2CipherOrder order = Sm2CipherOrder.C1C3C2)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (ciphertext.Length == 0)
            throw new ArgumentException("SM2 ciphertext cannot be empty.", nameof(ciphertext));

        var privBytes = ParseSm2PrivateKey(privateKey);
        var d = ParseScalar(privBytes);
        var privParam = new ECPrivateKeyParameters("EC", d, Sm2Domain);

        byte[] rawCipher;
        SM2Engine.Mode bcMode;

        if (ciphertext[0] == 0x30 && TryDecodeSm2CipherDerToC1C3C2(ciphertext, out var decodedC1C3C2))
        {
            rawCipher = decodedC1C3C2;
            bcMode = SM2Engine.Mode.C1C3C2;
        }
        else
        {
            rawCipher = ciphertext[0] == 0x04
                ? ciphertext
                : PrependUncompressedPrefix(ciphertext);
            bcMode = order == Sm2CipherOrder.C1C3C2
                ? SM2Engine.Mode.C1C3C2
                : SM2Engine.Mode.C1C2C3;
        }

        try
        {
            var engine = new SM2Engine(new SM3Digest(), bcMode);
            engine.Init(false, privParam);
            return engine.ProcessBlock(rawCipher, 0, rawCipher.Length);
        }
        catch (InvalidCipherTextException ex)
        {
            throw new CryptographicException("SM2 decryption failed: invalid ciphertext or C3 MAC mismatch.", ex);
        }
    }

    public static byte[] EncodeSm2CipherC1C3C2ToDer(byte[] c1c3c2)
    {
        if (c1c3c2.Length < 98 || c1c3c2[0] != 0x04)
            throw new ArgumentException("Expected uncompressed C1C3C2 ciphertext starting with 0x04.", nameof(c1c3c2));

        var x = new BigInteger(1, c1c3c2, 1, 32);
        var y = new BigInteger(1, c1c3c2, 33, 32);
        var c3 = new byte[32];
        Buffer.BlockCopy(c1c3c2, 65, c3, 0, 32);
        var c2 = new byte[c1c3c2.Length - 97];
        Buffer.BlockCopy(c1c3c2, 97, c2, 0, c2.Length);

        return new DerSequence(
            new DerInteger(x),
            new DerInteger(y),
            new DerOctetString(c3),
            new DerOctetString(c2)).GetDerEncoded();
    }

    public static bool TryDecodeSm2CipherDerToC1C3C2(byte[] derCipher, out byte[] c1c3c2)
    {
        c1c3c2 = [];
        try
        {
            var seq = Asn1Sequence.GetInstance(derCipher);
            if (seq.Count != 4)
                return false;

            var x = BigIntegers.AsUnsignedByteArray(32, DerInteger.GetInstance(seq[0]).PositiveValue);
            var y = BigIntegers.AsUnsignedByteArray(32, DerInteger.GetInstance(seq[1]).PositiveValue);
            var c3 = Asn1OctetString.GetInstance(seq[2]).GetOctets();
            var c2 = Asn1OctetString.GetInstance(seq[3]).GetOctets();
            if (c3.Length != 32 || c2.Length == 0)
                return false;

            c1c3c2 = new byte[1 + 32 + 32 + 32 + c2.Length];
            c1c3c2[0] = 0x04;
            Buffer.BlockCopy(x, 0, c1c3c2, 1, 32);
            Buffer.BlockCopy(y, 0, c1c3c2, 33, 32);
            Buffer.BlockCopy(c3, 0, c1c3c2, 65, 32);
            Buffer.BlockCopy(c2, 0, c1c3c2, 97, c2.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // SM3
    // -------------------------------------------------------------------------

    public static byte[] Sm3Hash(ReadOnlySpan<byte> data)
        => DigestService.Hash("sm3", data);

    // -------------------------------------------------------------------------
    // SM4 (ECB / CBC / GCM)
    // -------------------------------------------------------------------------

    public static Sm4EncryptResult Sm4Encrypt(
        byte[] plaintext,
        byte[] key,
        Sm4Mode mode,
        byte[]? ivOrNonce = null,
        byte[]? aad = null,
        bool pkcs7Padding = true)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ValidateSm4Key(key);

        switch (mode)
        {
            case Sm4Mode.Ecb:
            {
                if (!pkcs7Padding && plaintext.Length % Sm4BlockSize != 0)
                    throw new ArgumentException("SM4-ECB without padding requires input length to be a multiple of 16 bytes.");

                IBufferedCipher cipher = pkcs7Padding
                    ? new PaddedBufferedBlockCipher(new SM4Engine(), new Pkcs7Padding())
                    : new BufferedBlockCipher(new SM4Engine());
                cipher.Init(true, new KeyParameter(key));
                var ct = ProcessBufferedCipher(cipher, plaintext);
                return new Sm4EncryptResult(ct, null, ct);
            }
            case Sm4Mode.Cbc:
            {
                ValidateSm4Iv(ivOrNonce);
                if (!pkcs7Padding && plaintext.Length % Sm4BlockSize != 0)
                    throw new ArgumentException("SM4-CBC without padding requires input length to be a multiple of 16 bytes.");

                IBufferedCipher cipher = pkcs7Padding
                    ? new PaddedBufferedBlockCipher(new CbcBlockCipher(new SM4Engine()), new Pkcs7Padding())
                    : new BufferedBlockCipher(new CbcBlockCipher(new SM4Engine()));
                cipher.Init(true, new ParametersWithIV(new KeyParameter(key), ivOrNonce!));
                var ct = ProcessBufferedCipher(cipher, plaintext);
                return new Sm4EncryptResult(ct, null, ct);
            }
            case Sm4Mode.Gcm:
            {
                ValidateSm4GcmNonce(ivOrNonce);
                var gcm = new GcmBlockCipher(new SM4Engine());
                var parameters = new AeadParameters(new KeyParameter(key), Sm4GcmTagSize * 8, ivOrNonce!, aad);
                gcm.Init(true, parameters);

                var output = new byte[gcm.GetOutputSize(plaintext.Length)];
                int len = gcm.ProcessBytes(plaintext, 0, plaintext.Length, output, 0);
                len += gcm.DoFinal(output, len);

                var ctWithTag = len == output.Length ? output : output[..len];
                int ctLen = ctWithTag.Length - Sm4GcmTagSize;
                var ct = ctWithTag[..ctLen];
                var tag = ctWithTag[ctLen..];
                return new Sm4EncryptResult(ct, tag, ctWithTag);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), $"Unsupported SM4 mode: {mode}.");
        }
    }

    public static byte[] Sm4Decrypt(
        byte[] ciphertext,
        byte[] key,
        Sm4Mode mode,
        byte[]? ivOrNonce = null,
        byte[]? aad = null,
        byte[]? tag = null,
        bool pkcs7Padding = true)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ValidateSm4Key(key);

        try
        {
            switch (mode)
            {
                case Sm4Mode.Ecb:
                {
                    if (ciphertext.Length == 0 || ciphertext.Length % Sm4BlockSize != 0)
                        throw new CryptographicException("SM4-ECB ciphertext length must be a non-zero multiple of 16 bytes.");

                    IBufferedCipher cipher = pkcs7Padding
                        ? new PaddedBufferedBlockCipher(new SM4Engine(), new Pkcs7Padding())
                        : new BufferedBlockCipher(new SM4Engine());
                    cipher.Init(false, new KeyParameter(key));
                    return ProcessBufferedCipher(cipher, ciphertext);
                }
                case Sm4Mode.Cbc:
                {
                    ValidateSm4Iv(ivOrNonce);
                    if (ciphertext.Length == 0 || ciphertext.Length % Sm4BlockSize != 0)
                        throw new CryptographicException("SM4-CBC ciphertext length must be a non-zero multiple of 16 bytes.");

                    IBufferedCipher cipher = pkcs7Padding
                        ? new PaddedBufferedBlockCipher(new CbcBlockCipher(new SM4Engine()), new Pkcs7Padding())
                        : new BufferedBlockCipher(new CbcBlockCipher(new SM4Engine()));
                    cipher.Init(false, new ParametersWithIV(new KeyParameter(key), ivOrNonce!));
                    return ProcessBufferedCipher(cipher, ciphertext);
                }
                case Sm4Mode.Gcm:
                {
                    ValidateSm4GcmNonce(ivOrNonce);
                    byte[] combined;
                    if (tag is { Length: > 0 })
                    {
                        if (tag.Length != Sm4GcmTagSize)
                            throw new ArgumentException($"SM4-GCM authentication tag must be exactly {Sm4GcmTagSize} bytes.", nameof(tag));

                        combined = new byte[ciphertext.Length + tag.Length];
                        Buffer.BlockCopy(ciphertext, 0, combined, 0, ciphertext.Length);
                        Buffer.BlockCopy(tag, 0, combined, ciphertext.Length, tag.Length);
                    }
                    else
                    {
                        if (ciphertext.Length < Sm4GcmTagSize)
                            throw new CryptographicException($"SM4-GCM ciphertext must include a {Sm4GcmTagSize}-byte authentication tag.");
                        combined = ciphertext;
                    }

                    var gcm = new GcmBlockCipher(new SM4Engine());
                    var parameters = new AeadParameters(new KeyParameter(key), Sm4GcmTagSize * 8, ivOrNonce!, aad);
                    gcm.Init(false, parameters);

                    var output = new byte[gcm.GetOutputSize(combined.Length)];
                    int len = gcm.ProcessBytes(combined, 0, combined.Length, output, 0);
                    len += gcm.DoFinal(output, len);
                    return len == output.Length ? output : output[..len];
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), $"Unsupported SM4 mode: {mode}.");
            }
        }
        catch (InvalidCipherTextException ex)
        {
            throw new CryptographicException($"SM4-{mode} decryption failed: invalid ciphertext, padding, or authentication tag.", ex);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static BigInteger ParseScalar(byte[] raw)
    {
        if (raw is null || raw.Length == 0 || raw.Length > 32)
            throw new ArgumentException("SM2 private key must be 1..32 bytes.", nameof(raw));

        var d = new BigInteger(1, raw);
        if (d.SignValue <= 0 || d.CompareTo(Sm2Domain.N) >= 0)
            throw new ArgumentException("SM2 private key scalar is out of range [1, n-1].", nameof(raw));
        return d;
    }

    private static byte[] NormalizeUncompressedPublicKey(byte[] raw)
    {
        if (raw.Length == 64)
        {
            var prefixed = new byte[65];
            prefixed[0] = 0x04;
            Buffer.BlockCopy(raw, 0, prefixed, 1, 64);
            raw = prefixed;
        }

        if (raw.Length is not (65 or 33))
            throw new ArgumentException("SM2 public key must be 65 bytes (04||X||Y), 64 bytes (X||Y), or 33 bytes compressed.", nameof(raw));

        Org.BouncyCastle.Math.EC.ECPoint point = Sm2Domain.Curve.DecodePoint(raw).Normalize();
        if (point.IsInfinity || !point.IsValid())
            throw new ArgumentException("SM2 public key point is not on curve sm2p256v1.", nameof(raw));

        return point.GetEncoded(compressed: false);
    }

    internal static ECPublicKeyParameters BuildPublicKeyParameters(byte[] publicKeyBytes)
    {
        var normalized = NormalizeUncompressedPublicKey(publicKeyBytes);
        var point = Sm2Domain.Curve.DecodePoint(normalized).Normalize();
        return new ECPublicKeyParameters("EC", point, Sm2Domain);
    }

    private static byte[] PrependUncompressedPrefix(byte[] bytes)
    {
        var result = new byte[bytes.Length + 1];
        result[0] = 0x04;
        Buffer.BlockCopy(bytes, 0, result, 1, bytes.Length);
        return result;
    }

    private static byte[] ProcessBufferedCipher(IBufferedCipher cipher, byte[] input)
    {
        var output = new byte[cipher.GetOutputSize(input.Length)];
        int len = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        len += cipher.DoFinal(output, len);
        return len == output.Length ? output : output[..len];
    }

    private static void ValidateSm4Key(byte[] key)
    {
        if (key is null || key.Length != Sm4KeySize)
            throw new ArgumentException($"SM4 key must be exactly {Sm4KeySize} bytes (128 bits).", nameof(key));
    }

    private static void ValidateSm4Iv(byte[]? iv)
    {
        if (iv is null || iv.Length != Sm4BlockSize)
            throw new ArgumentException($"SM4-CBC IV must be exactly {Sm4BlockSize} bytes.", nameof(iv));
    }

    private static void ValidateSm4GcmNonce(byte[]? nonce)
    {
        if (nonce is null || nonce.Length != Sm4GcmNonceSize)
            throw new ArgumentException($"SM4-GCM nonce must be exactly {Sm4GcmNonceSize} bytes.", nameof(nonce));
    }

    private static string WritePem(string label, byte[] der)
    {
        return PemEncoding.WriteString(label, der);
    }
}

public sealed record Sm2KeyPairResult(
    string PrivateKeyHex,
    string PublicKeyHex,
    string? PrivateKeyPem,
    string? PublicKeyPem);

public sealed record Sm4EncryptResult(
    byte[] Ciphertext,
    byte[]? Tag,
    byte[] CiphertextWithTag);
