using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PuddingCrypto;

/// <summary>
/// General-purpose encodings (hex, base64, base64url, base58, base58check, url, unicode_escape, html_entity)
/// and non-verifying JWT inspection.
/// </summary>
public static class EncodingService
{
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private static readonly int[] Base58DecodeMap = BuildBase58DecodeMap();

    public static string Encode(string scheme, byte[] data, byte? versionByte = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var normalized = NormalizeScheme(scheme);

        return normalized switch
        {
            "hex" => Convert.ToHexString(data).ToLowerInvariant(),
            "base64" => Convert.ToBase64String(data),
            "base64url" => EncodeBase64Url(data),
            "base58" => EncodeBase58(data),
            "base58check" => EncodeBase58Check(data, versionByte),
            "url" => Uri.EscapeDataString(Encoding.UTF8.GetString(data)),
            "unicode_escape" => EncodeUnicodeEscape(Encoding.UTF8.GetString(data)),
            "html_entity" => WebUtility.HtmlEncode(Encoding.UTF8.GetString(data)),
            _ => throw new ArgumentException($"Unsupported encoding scheme: '{scheme}'.", nameof(scheme)),
        };
    }

    public static string EncodeText(string scheme, string text, byte? versionByte = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = NormalizeScheme(scheme);

        return normalized switch
        {
            "url" => Uri.EscapeDataString(text),
            "unicode_escape" => EncodeUnicodeEscape(text),
            "html_entity" => WebUtility.HtmlEncode(text),
            _ => Encode(normalized, Encoding.UTF8.GetBytes(text), versionByte),
        };
    }

    public static DecodeResult Decode(string scheme, string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var normalized = NormalizeScheme(scheme);

        switch (normalized)
        {
            case "hex":
            {
                var bytes = DecodeHex(input);
                return new DecodeResult(bytes, TryDecodeUtf8(bytes), null);
            }
            case "base64":
            {
                var cleaned = RemoveWhitespace(input);
                var bytes = Convert.FromBase64String(cleaned);
                return new DecodeResult(bytes, TryDecodeUtf8(bytes), null);
            }
            case "base64url":
            {
                var bytes = DecodeBase64Url(input);
                return new DecodeResult(bytes, TryDecodeUtf8(bytes), null);
            }
            case "base58":
            {
                var bytes = DecodeBase58(input.Trim());
                return new DecodeResult(bytes, TryDecodeUtf8(bytes), null);
            }
            case "base58check":
            {
                var (payload, version) = DecodeBase58Check(input.Trim());
                return new DecodeResult(payload, TryDecodeUtf8(payload), version);
            }
            case "url":
            {
                var decoded = Uri.UnescapeDataString(input);
                return new DecodeResult(Encoding.UTF8.GetBytes(decoded), decoded, null);
            }
            case "unicode_escape":
            {
                var decoded = DecodeUnicodeEscape(input);
                return new DecodeResult(Encoding.UTF8.GetBytes(decoded), decoded, null);
            }
            case "html_entity":
            {
                var decoded = WebUtility.HtmlDecode(input);
                return new DecodeResult(Encoding.UTF8.GetBytes(decoded), decoded, null);
            }
            default:
                throw new ArgumentException($"Unsupported encoding scheme: '{scheme}'.", nameof(scheme));
        }
    }

    public static JwtDecodeResult DecodeJwt(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("JWT token is required.", nameof(token));

        var trimmed = token.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["Bearer ".Length..].Trim();

        var parts = trimmed.Split('.');
        if (parts.Length is < 2 or > 3)
            throw new FormatException("Invalid JWT format: expected 2 or 3 dot-separated segments.");

        var headerBytes = DecodeBase64Url(parts[0]);
        var payloadBytes = DecodeBase64Url(parts[1]);

        var headerJson = Encoding.UTF8.GetString(headerBytes);
        var payloadJson = Encoding.UTF8.GetString(payloadBytes);

        using var headerDoc = JsonDocument.Parse(headerJson);
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        var signature = parts.Length == 3 ? parts[2] : string.Empty;
        return new JwtDecodeResult(
            Header: headerDoc.RootElement.Clone(),
            Payload: payloadDoc.RootElement.Clone(),
            SignatureBase64Url: signature,
            SignatureVerified: false);
    }

    public static byte[] DecodeHex(string input)
    {
        var cleaned = RemoveWhitespace(input);
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[2..];

        if (cleaned.Length % 2 != 0)
            throw new FormatException("Hex string must have an even number of characters.");

        return Convert.FromHexString(cleaned);
    }

    public static string EncodeBase64Url(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static byte[] DecodeBase64Url(string input)
    {
        var cleaned = RemoveWhitespace(input)
            .Replace('-', '+')
            .Replace('_', '/');

        var mod = cleaned.Length % 4;
        if (mod == 1)
            throw new FormatException("Invalid Base64Url length.");

        if (mod == 2)
            cleaned += "==";
        else if (mod == 3)
            cleaned += "=";

        return Convert.FromBase64String(cleaned);
    }

    public static string EncodeBase58(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;

        int leadingZeros = 0;
        while (leadingZeros < data.Length && data[leadingZeros] == 0)
            leadingZeros++;

        var value = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var chars = new List<char>(data.Length * 2);
        while (value > 0)
        {
            value = BigInteger.DivRem(value, 58, out var rem);
            chars.Add(Base58Alphabet[(int)rem]);
        }

        for (int i = 0; i < leadingZeros; i++)
            chars.Add(Base58Alphabet[0]);

        chars.Reverse();
        return new string(chars.ToArray());
    }

    public static byte[] DecodeBase58(string input)
    {
        if (string.IsNullOrEmpty(input))
            return [];

        int leadingOnes = 0;
        while (leadingOnes < input.Length && input[leadingOnes] == Base58Alphabet[0])
            leadingOnes++;

        var value = BigInteger.Zero;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            int digit = c < 128 ? Base58DecodeMap[c] : -1;
            if (digit < 0)
                throw new FormatException($"Invalid Base58 character '{c}' at index {i}.");

            value = value * 58 + digit;
        }

        byte[] raw = value.IsZero
            ? []
            : value.ToByteArray(isUnsigned: true, isBigEndian: true);

        if (leadingOnes == 0)
            return raw;

        var result = new byte[leadingOnes + raw.Length];
        Buffer.BlockCopy(raw, 0, result, leadingOnes, raw.Length);
        return result;
    }

    public static string EncodeBase58Check(ReadOnlySpan<byte> payload, byte? versionByte = null)
    {
        int offset = versionByte.HasValue ? 1 : 0;
        var buffer = new byte[offset + payload.Length + 4];
        if (versionByte.HasValue)
            buffer[0] = versionByte.Value;

        payload.CopyTo(buffer.AsSpan(offset));

        var dataSpan = buffer.AsSpan(0, offset + payload.Length);
        Span<byte> hash1 = stackalloc byte[32];
        Span<byte> hash2 = stackalloc byte[32];
        SHA256.HashData(dataSpan, hash1);
        SHA256.HashData(hash1, hash2);

        hash2[..4].CopyTo(buffer.AsSpan(offset + payload.Length));
        return EncodeBase58(buffer);
    }

    public static (byte[] Payload, byte? VersionByte) DecodeBase58Check(string input)
    {
        var decoded = DecodeBase58(input);
        if (decoded.Length < 4)
            throw new FormatException("Base58Check payload is too short to contain a 4-byte checksum.");

        int dataLen = decoded.Length - 4;
        var data = decoded.AsSpan(0, dataLen);
        var expectedChecksum = decoded.AsSpan(dataLen, 4);

        Span<byte> hash1 = stackalloc byte[32];
        Span<byte> hash2 = stackalloc byte[32];
        SHA256.HashData(data, hash1);
        SHA256.HashData(hash1, hash2);

        if (!CryptographicOperations.FixedTimeEquals(expectedChecksum, hash2[..4]))
            throw new FormatException("Base58Check checksum verification failed.");

        byte? version = dataLen > 0 ? data[0] : null;
        return (data.ToArray(), version);
    }

    public static string EncodeUnicodeEscape(string input)
    {
        var sb = new StringBuilder(input.Length * 2);
        foreach (char c in input)
        {
            if (c is >= (char)0x20 and <= (char)0x7E && c != '\\')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append("\\u");
                sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    public static string DecodeUnicodeEscape(string input)
    {
        var sb = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != '\\' || i + 1 >= input.Length)
            {
                sb.Append(input[i]);
                continue;
            }

            char next = input[i + 1];
            if (next == 'u' && i + 5 < input.Length &&
                int.TryParse(input.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int uVal))
            {
                sb.Append((char)uVal);
                i += 5;
            }
            else if (next == 'U' && i + 9 < input.Length &&
                int.TryParse(input.AsSpan(i + 2, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int bigUVal))
            {
                sb.Append(char.ConvertFromUtf32(bigUVal));
                i += 9;
            }
            else if (next == 'x' && i + 3 < input.Length &&
                int.TryParse(input.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int xVal))
            {
                sb.Append((char)xVal);
                i += 3;
            }
            else
            {
                switch (next)
                {
                    case '\\': sb.Append('\\'); i++; break;
                    case '"': sb.Append('"'); i++; break;
                    case '\'': sb.Append('\''); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case '0': sb.Append('\0'); i++; break;
                    default: sb.Append('\\'); break;
                }
            }
        }

        return sb.ToString();
    }

    private static string NormalizeScheme(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme))
            throw new ArgumentException("Encoding scheme is required.", nameof(scheme));

        return scheme.Trim().ToLowerInvariant().Replace('-', '_');
    }

    private static string RemoveWhitespace(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }

        return sb.ToString();
    }

    private static string? TryDecodeUtf8(byte[] bytes)
    {
        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static int[] BuildBase58DecodeMap()
    {
        var map = new int[128];
        Array.Fill(map, -1);
        for (int i = 0; i < Base58Alphabet.Length; i++)
            map[Base58Alphabet[i]] = i;
        return map;
    }
}

public sealed record DecodeResult(byte[] Bytes, string? Utf8Text, byte? VersionByte);

public sealed record JwtDecodeResult(
    JsonElement Header,
    JsonElement Payload,
    string SignatureBase64Url,
    bool SignatureVerified);
