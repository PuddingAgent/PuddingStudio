using System.Numerics;
using System.Security.Cryptography;

namespace PuddingCrypto;

/// <summary>
/// RSA key generation, signing/verification (PKCS#1 v1.5 / PSS), encryption/decryption (PKCS#1 v1.5 / OAEP),
/// and key inspection (PKCS#1 / PKCS#8 / SPKI in PEM or DER).
/// </summary>
public static class RsaCryptoService
{
    private static readonly int[] SupportedKeySizes = [2048, 3072, 4096];

    public static RsaKeyPairResult GenerateKeyPair(int keySizeBits = 2048)
    {
        if (!SupportedKeySizes.Contains(keySizeBits))
            throw new ArgumentException("RSA keySizeBits must be 2048, 3072, or 4096.", nameof(keySizeBits));

        using var rsa = RSA.Create(keySizeBits);
        var privatePem = rsa.ExportPkcs8PrivateKeyPem();
        var publicPem = rsa.ExportSubjectPublicKeyInfoPem();
        var spkiDer = rsa.ExportSubjectPublicKeyInfo();

        return new RsaKeyPairResult(
            KeySizeBits: rsa.KeySize,
            PrivateKeyPem: privatePem,
            PublicKeyPem: publicPem,
            PublicKeySha256Fingerprint: Convert.ToHexString(SHA256.HashData(spkiDer)).ToLowerInvariant());
    }

    public static byte[] Sign(
        byte[] data,
        string privateKeyPemOrDer,
        string padding = "pkcs1",
        string hashAlgorithm = "sha256")
    {
        ArgumentNullException.ThrowIfNull(data);
        using var rsa = LoadRsaKey(privateKeyPemOrDer, requirePrivate: true, out _, out _);
        var hashName = ParseHashAlgorithm(hashAlgorithm);
        var sigPadding = ParseSignaturePadding(padding);
        return rsa.SignData(data, hashName, sigPadding);
    }

    public static bool Verify(
        byte[] data,
        byte[] signature,
        string publicOrPrivateKeyPemOrDer,
        string padding = "pkcs1",
        string hashAlgorithm = "sha256")
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(signature);
        using var rsa = LoadRsaKey(publicOrPrivateKeyPemOrDer, requirePrivate: false, out _, out _);
        var hashName = ParseHashAlgorithm(hashAlgorithm);
        var sigPadding = ParseSignaturePadding(padding);
        return rsa.VerifyData(data, signature, hashName, sigPadding);
    }

    public static byte[] Encrypt(
        byte[] plaintext,
        string publicOrPrivateKeyPemOrDer,
        string padding = "oaep",
        string hashAlgorithm = "sha256")
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        using var rsa = LoadRsaKey(publicOrPrivateKeyPemOrDer, requirePrivate: false, out _, out _);
        var encPadding = ParseEncryptionPadding(padding, hashAlgorithm);
        return rsa.Encrypt(plaintext, encPadding);
    }

    public static byte[] Decrypt(
        byte[] ciphertext,
        string privateKeyPemOrDer,
        string padding = "oaep",
        string hashAlgorithm = "sha256")
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        using var rsa = LoadRsaKey(privateKeyPemOrDer, requirePrivate: true, out _, out _);
        var encPadding = ParseEncryptionPadding(padding, hashAlgorithm);
        return rsa.Decrypt(ciphertext, encPadding);
    }

    public static RsaKeyInfo ParseKey(string keyPemOrDer)
    {
        using var rsa = LoadRsaKey(keyPemOrDer, requirePrivate: false, out var isPrivate, out var format);
        var parameters = rsa.ExportParameters(includePrivateParameters: false);
        var spkiDer = rsa.ExportSubjectPublicKeyInfo();

        var exponentBytes = parameters.Exponent ?? [];
        var exponentInt = exponentBytes.Length > 0
            ? new BigInteger(exponentBytes, isUnsigned: true, isBigEndian: true)
            : BigInteger.Zero;

        var modulusHex = parameters.Modulus is { Length: > 0 }
            ? Convert.ToHexString(parameters.Modulus).ToLowerInvariant()
            : string.Empty;

        return new RsaKeyInfo(
            KeyType: isPrivate ? "private" : "public",
            Format: format,
            KeySizeBits: rsa.KeySize,
            ExponentDecimal: exponentInt.ToString(),
            ExponentHex: Convert.ToHexString(exponentBytes).ToLowerInvariant(),
            ModulusHexPreview: modulusHex.Length > 64 ? modulusHex[..64] + "..." : modulusHex,
            Sha256Fingerprint: Convert.ToHexString(SHA256.HashData(spkiDer)).ToLowerInvariant(),
            Sha1Fingerprint: Convert.ToHexString(SHA1.HashData(spkiDer)).ToLowerInvariant());
    }

    private static RSA LoadRsaKey(string keyPemOrDer, bool requirePrivate, out bool isPrivate, out string format)
    {
        if (string.IsNullOrWhiteSpace(keyPemOrDer))
            throw new ArgumentException("RSA key is required.", nameof(keyPemOrDer));

        var trimmed = keyPemOrDer.Trim();
        var rsa = RSA.Create();
        try
        {
            if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            {
                if (trimmed.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal))
                {
                    rsa.ImportFromPem(trimmed);
                    isPrivate = true;
                    format = "PKCS#8";
                    return rsa;
                }

                if (trimmed.Contains("BEGIN RSA PRIVATE KEY", StringComparison.Ordinal))
                {
                    rsa.ImportFromPem(trimmed);
                    isPrivate = true;
                    format = "PKCS#1";
                    return rsa;
                }

                if (trimmed.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal))
                {
                    if (requirePrivate)
                        throw new ArgumentException("A private RSA key is required for this operation.");
                    rsa.ImportFromPem(trimmed);
                    isPrivate = false;
                    format = "SPKI";
                    return rsa;
                }

                if (trimmed.Contains("BEGIN RSA PUBLIC KEY", StringComparison.Ordinal))
                {
                    if (requirePrivate)
                        throw new ArgumentException("A private RSA key is required for this operation.");
                    rsa.ImportFromPem(trimmed);
                    isPrivate = false;
                    format = "PKCS#1";
                    return rsa;
                }

                throw new FormatException("Unsupported PEM block type for RSA key.");
            }

            byte[] der = DecodeDerString(trimmed);

            if (TryImport(() => rsa.ImportPkcs8PrivateKey(der, out _)))
            {
                isPrivate = true;
                format = "PKCS#8";
                return rsa;
            }

            if (TryImport(() => rsa.ImportRSAPrivateKey(der, out _)))
            {
                isPrivate = true;
                format = "PKCS#1";
                return rsa;
            }

            if (!requirePrivate)
            {
                if (TryImport(() => rsa.ImportSubjectPublicKeyInfo(der, out _)))
                {
                    isPrivate = false;
                    format = "SPKI";
                    return rsa;
                }

                if (TryImport(() => rsa.ImportRSAPublicKey(der, out _)))
                {
                    isPrivate = false;
                    format = "PKCS#1";
                    return rsa;
                }
            }

            throw new FormatException(requirePrivate
                ? "Unable to parse RSA private key (supported: PKCS#8, PKCS#1 in PEM or DER)."
                : "Unable to parse RSA key (supported: PKCS#8, PKCS#1, SPKI in PEM or DER).");
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    private static bool TryImport(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] DecodeDerString(string input)
    {
        var cleaned = input.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);

        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return EncodingService.DecodeHex(cleaned);

        bool allHex = cleaned.Length % 2 == 0 && cleaned.All(Uri.IsHexDigit);
        if (allHex && cleaned.StartsWith("30", StringComparison.OrdinalIgnoreCase))
            return Convert.FromHexString(cleaned);

        return Convert.FromBase64String(cleaned);
    }

    private static HashAlgorithmName ParseHashAlgorithm(string hashAlgorithm)
    {
        return (hashAlgorithm?.Trim().ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal)) switch
        {
            null or "" or "sha256" => HashAlgorithmName.SHA256,
            "sha384" => HashAlgorithmName.SHA384,
            "sha512" => HashAlgorithmName.SHA512,
            _ => throw new ArgumentException($"Unsupported RSA hash algorithm: '{hashAlgorithm}'. Supported: sha256, sha384, sha512.", nameof(hashAlgorithm)),
        };
    }

    private static RSASignaturePadding ParseSignaturePadding(string padding)
    {
        return (padding?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "pkcs1" or "pkcs1v15" => RSASignaturePadding.Pkcs1,
            "pss" => RSASignaturePadding.Pss,
            _ => throw new ArgumentException($"Unsupported RSA signature padding: '{padding}'. Supported: pkcs1, pss.", nameof(padding)),
        };
    }

    private static RSAEncryptionPadding ParseEncryptionPadding(string padding, string hashAlgorithm)
    {
        var normalized = padding?.Trim().ToLowerInvariant();
        if (normalized is "pkcs1" or "pkcs1v15")
            return RSAEncryptionPadding.Pkcs1;

        if (normalized is null or "" or "oaep" or "oaep-sha256" or "oaep_sha256")
        {
            var hash = ParseHashAlgorithm(hashAlgorithm);
            if (hash == HashAlgorithmName.SHA256) return RSAEncryptionPadding.OaepSHA256;
            if (hash == HashAlgorithmName.SHA384) return RSAEncryptionPadding.OaepSHA384;
            if (hash == HashAlgorithmName.SHA512) return RSAEncryptionPadding.OaepSHA512;
        }

        throw new ArgumentException($"Unsupported RSA encryption padding: '{padding}'. Supported: pkcs1, oaep.", nameof(padding));
    }
}

public sealed record RsaKeyPairResult(
    int KeySizeBits,
    string PrivateKeyPem,
    string PublicKeyPem,
    string PublicKeySha256Fingerprint);

public sealed record RsaKeyInfo(
    string KeyType,
    string Format,
    int KeySizeBits,
    string ExponentDecimal,
    string ExponentHex,
    string ModulusHexPreview,
    string Sha256Fingerprint,
    string Sha1Fingerprint);
