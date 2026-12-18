using System.Security.Cryptography;
using System.Text;
using github.hyfree.GM.HDKF;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace PuddingCrypto;

/// <summary>
/// Hashing (MD5, SHA-1, SHA-256/384/512, SHA3-256, SM3), HMAC, PBKDF2, HKDF, and hash identification.
/// </summary>
public static class DigestService
{
    private const int StreamBufferSize = 64 * 1024;
    private const int MaxPbkdf2Iterations = 10_000_000;
    private const int MaxDerivedKeyLength = 4096;

    public static byte[] Hash(string algorithm, ReadOnlySpan<byte> data)
    {
        var alg = NormalizeAlgorithm(algorithm);
        return alg switch
        {
            "md5" => MD5.HashData(data),
            "sha1" => SHA1.HashData(data),
            "sha256" => SHA256.HashData(data),
            "sha384" => SHA384.HashData(data),
            "sha512" => SHA512.HashData(data),
            "sha3-256" => HashSha3_256(data),
            "sm3" => HashWithBouncyDigest(new SM3Digest(), data),
            _ => throw new ArgumentException($"Unsupported hash algorithm: '{algorithm}'.", nameof(algorithm)),
        };
    }

    public static async Task<byte[]> HashStreamAsync(string algorithm, Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var alg = NormalizeAlgorithm(algorithm);

        switch (alg)
        {
            case "md5":
                return await MD5.HashDataAsync(stream, ct).ConfigureAwait(false);
            case "sha1":
                return await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
            case "sha256":
                return await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            case "sha384":
                return await SHA384.HashDataAsync(stream, ct).ConfigureAwait(false);
            case "sha512":
                return await SHA512.HashDataAsync(stream, ct).ConfigureAwait(false);
            case "sha3-256":
                if (SHA3_256.IsSupported)
                    return await SHA3_256.HashDataAsync(stream, ct).ConfigureAwait(false);
                return await HashStreamWithBouncyDigestAsync(new Sha3Digest(256), stream, ct).ConfigureAwait(false);
            case "sm3":
                return await HashStreamWithBouncyDigestAsync(new SM3Digest(), stream, ct).ConfigureAwait(false);
            default:
                throw new ArgumentException($"Unsupported hash algorithm: '{algorithm}'.", nameof(algorithm));
        }
    }

    public static byte[] Hmac(string algorithm, byte[] key, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(key);
        var alg = NormalizeAlgorithm(algorithm);

        return alg switch
        {
            "md5" => HMACMD5.HashData(key, data),
            "sha1" => HMACSHA1.HashData(key, data),
            "sha256" => HMACSHA256.HashData(key, data),
            "sha384" => HMACSHA384.HashData(key, data),
            "sha512" => HMACSHA512.HashData(key, data),
            "sha3-256" => HmacWithBouncyDigest(new Sha3Digest(256), key, data),
            "sm3" => HmacWithBouncyDigest(new SM3Digest(), key, data),
            _ => throw new ArgumentException($"Unsupported HMAC algorithm: '{algorithm}'.", nameof(algorithm)),
        };
    }

    public static byte[] Pbkdf2(string algorithm, byte[] password, byte[] salt, int iterations, int dkLen)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(salt);

        if (iterations is < 1 or > MaxPbkdf2Iterations)
            throw new ArgumentOutOfRangeException(nameof(iterations), $"Iterations must be between 1 and {MaxPbkdf2Iterations}.");
        if (dkLen is < 1 or > MaxDerivedKeyLength)
            throw new ArgumentOutOfRangeException(nameof(dkLen), $"dkLen must be between 1 and {MaxDerivedKeyLength}.");

        var alg = NormalizeAlgorithm(algorithm);
        return alg switch
        {
            "hmac-sha256" or "sha256" => Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, dkLen),
            "hmac-sm3" or "sm3" => DerivePbkdf2Sm3(password, salt, iterations, dkLen),
            _ => throw new ArgumentException($"Unsupported PBKDF2 algorithm: '{algorithm}'. Supported: hmac_sha256, hmac_sm3.", nameof(algorithm)),
        };
    }

    public static byte[] Hkdf(string algorithm, byte[] ikm, byte[]? salt, byte[]? info, int length)
    {
        ArgumentNullException.ThrowIfNull(ikm);

        var alg = NormalizeAlgorithm(algorithm);
        int hashLen = 32;
        if (length is < 1 or > 255 * 32)
            throw new ArgumentOutOfRangeException(nameof(length), $"HKDF output length must be between 1 and {255 * hashLen}.");

        switch (alg)
        {
            case "sha256" or "hmac-sha256":
                return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt, info);
            case "sm3" or "hmac-sm3":
            {
                var effectiveSalt = salt is { Length: > 0 } ? salt : new byte[hashLen];
                var effectiveInfo = info ?? [];
                var prk = HKDFUtil.HKDF_Extract(ikm, effectiveSalt);
                return HKDFUtil.HKDF_Expand(prk, effectiveInfo, length);
            }
            default:
                throw new ArgumentException($"Unsupported HKDF algorithm: '{algorithm}'. Supported: sha256, sm3.", nameof(algorithm));
        }
    }

    public static HashIdentificationResult Identify(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Input hash string is required.", nameof(input));

        var trimmed = input.Trim();
        var candidates = new List<HashCandidate>();

        // Recognize structured password hash formats first.
        if (trimmed.StartsWith("$2a$", StringComparison.Ordinal) ||
            trimmed.StartsWith("$2b$", StringComparison.Ordinal) ||
            trimmed.StartsWith("$2y$", StringComparison.Ordinal))
        {
            candidates.Add(new HashCandidate("bcrypt", 0.98, "Modular crypt prefix $2a$/$2b$/$2y$"));
            return new HashIdentificationResult("structured", trimmed.Length, null, candidates);
        }

        if (trimmed.StartsWith("$argon2", StringComparison.Ordinal))
        {
            candidates.Add(new HashCandidate("argon2", 0.98, "Modular crypt prefix $argon2"));
            return new HashIdentificationResult("structured", trimmed.Length, null, candidates);
        }

        var hexCandidate = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (IsHex(hexCandidate) && hexCandidate.Length % 2 == 0)
        {
            int byteLen = hexCandidate.Length / 2;
            AddCandidatesByByteLength(candidates, byteLen, isHex: true);
            return new HashIdentificationResult("hex", hexCandidate.Length, byteLen, candidates);
        }

        if (TryDecodeBase64OrUrl(trimmed, out var decodedBytes))
        {
            AddCandidatesByByteLength(candidates, decodedBytes.Length, isHex: false);
            return new HashIdentificationResult("base64", trimmed.Length, decodedBytes.Length, candidates);
        }

        return new HashIdentificationResult("unknown", trimmed.Length, null, candidates);
    }

    private static void AddCandidatesByByteLength(List<HashCandidate> candidates, int byteLen, bool isHex)
    {
        var encodingNote = isHex ? "hex" : "base64";
        switch (byteLen)
        {
            case 16:
                candidates.Add(new HashCandidate("md5", 0.90, $"128-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("md4", 0.25, $"128-bit ({byteLen}B) legacy digest"));
                break;
            case 20:
                candidates.Add(new HashCandidate("sha1", 0.90, $"160-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("ripemd160", 0.30, $"160-bit ({byteLen}B) {encodingNote} digest"));
                break;
            case 28:
                candidates.Add(new HashCandidate("sha224", 0.75, $"224-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("sha3-224", 0.40, $"224-bit ({byteLen}B) {encodingNote} digest"));
                break;
            case 32:
                candidates.Add(new HashCandidate("sha256", 0.85, $"256-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("sm3", 0.65, $"256-bit ({byteLen}B) GM/T 0004 {encodingNote} digest"));
                candidates.Add(new HashCandidate("sha3-256", 0.55, $"256-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("blake2s-256", 0.35, $"256-bit ({byteLen}B) {encodingNote} digest"));
                break;
            case 48:
                candidates.Add(new HashCandidate("sha384", 0.85, $"384-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("sha3-384", 0.45, $"384-bit ({byteLen}B) {encodingNote} digest"));
                break;
            case 64:
                candidates.Add(new HashCandidate("sha512", 0.85, $"512-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("sha3-512", 0.50, $"512-bit ({byteLen}B) {encodingNote} digest"));
                candidates.Add(new HashCandidate("blake2b-512", 0.40, $"512-bit ({byteLen}B) {encodingNote} digest"));
                break;
        }
    }

    private static byte[] HashSha3_256(ReadOnlySpan<byte> data)
    {
        if (SHA3_256.IsSupported)
            return SHA3_256.HashData(data);

        return HashWithBouncyDigest(new Sha3Digest(256), data);
    }

    private static byte[] HashWithBouncyDigest(IDigest digest, ReadOnlySpan<byte> data)
    {
        if (!data.IsEmpty)
            digest.BlockUpdate(data);

        var output = new byte[digest.GetDigestSize()];
        digest.DoFinal(output, 0);
        return output;
    }

    private static async Task<byte[]> HashStreamWithBouncyDigestAsync(IDigest digest, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[StreamBufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            digest.BlockUpdate(buffer, 0, read);
        }

        var output = new byte[digest.GetDigestSize()];
        digest.DoFinal(output, 0);
        return output;
    }

    private static byte[] HmacWithBouncyDigest(IDigest digest, byte[] key, ReadOnlySpan<byte> data)
    {
        var hmac = new HMac(digest);
        hmac.Init(new KeyParameter(key));
        if (!data.IsEmpty)
            hmac.BlockUpdate(data);

        var output = new byte[hmac.GetMacSize()];
        hmac.DoFinal(output, 0);
        return output;
    }

    private static byte[] DerivePbkdf2Sm3(byte[] password, byte[] salt, int iterations, int dkLen)
    {
        var generator = new Pkcs5S2ParametersGenerator(new SM3Digest());
        generator.Init(password, salt, iterations);
        var keyParam = (KeyParameter)generator.GenerateDerivedMacParameters(dkLen * 8);
        return keyParam.GetKey();
    }

    private static string NormalizeAlgorithm(string algorithm)
    {
        if (string.IsNullOrWhiteSpace(algorithm))
            throw new ArgumentException("Algorithm is required.", nameof(algorithm));

        return algorithm.Trim().ToLowerInvariant().Replace('_', '-');
    }

    private static bool IsHex(string s)
    {
        if (s.Length == 0)
            return false;
        foreach (char c in s)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    private static bool TryDecodeBase64OrUrl(string s, out byte[] bytes)
    {
        bytes = [];
        if (s.Length < 4)
            return false;

        try
        {
            bytes = s.Contains('-') || s.Contains('_')
                ? EncodingService.DecodeBase64Url(s)
                : Convert.FromBase64String(s);
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record HashCandidate(string Algorithm, double Confidence, string Reason);

public sealed record HashIdentificationResult(
    string DetectedEncoding,
    int InputLength,
    int? ByteLength,
    IReadOnlyList<HashCandidate> Candidates);
