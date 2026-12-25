using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PuddingAuthentication;

/// <summary>RFC 6238, Google Authenticator 的 SHA-1 / 6 位 / 30 秒配置。</summary>
public static class TotpAlgorithm
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] GenerateSecret() => RandomNumberGenerator.GetBytes(20);

    public static string Base32(ReadOnlySpan<byte> bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int bits = 0, buffer = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                output.Append(Alphabet[(buffer >> bits) & 31]);
            }
        }
        if (bits > 0) output.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return output.ToString();
    }

    public static byte[] DecodeBase32(string text)
    {
        var bytes = new byte[text.Length * 5 / 8];
        int bits = 0, buffer = 0, offset = 0;
        foreach (var c in text)
        {
            int value = Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (value < 0) throw new FormatException();
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            bytes[offset++] = (byte)(buffer >> bits);
        }
        if (bits >= 5 || (buffer & ((1 << bits) - 1)) != 0) throw new FormatException();
        return bytes;
    }

    public static string ComputeCode(ReadOnlySpan<byte> secret, long timeStep)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);
        var digest = HMACSHA1.HashData(secret, counter);
        int offset = digest[^1] & 15;
        int value = BinaryPrimitives.ReadInt32BigEndian(digest.AsSpan(offset)) & int.MaxValue;
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static bool Verify(ReadOnlySpan<byte> secret, string code, DateTimeOffset now,
        long? lastAcceptedStep, out long matchedStep)
    {
        matchedStep = -1;
        if (code is not { Length: 6 } || code.Any(c => !char.IsAsciiDigit(c))) return false;
        var input = Encoding.ASCII.GetBytes(code);
        long current = now.ToUnixTimeSeconds() / 30;
        for (long step = current - 1; step <= current + 1; step++)
        {
            var expected = Encoding.ASCII.GetBytes(ComputeCode(secret, step));
            if (CryptographicOperations.FixedTimeEquals(expected, input) && step > (lastAcceptedStep ?? -1))
                matchedStep = step;
        }
        return matchedStep >= 0;
    }

    public static string BuildOtpAuthUri(string issuer, string account, string base32Secret)
    {
        string name = Uri.EscapeDataString(issuer);
        return $"otpauth://totp/{name}:{Uri.EscapeDataString(account)}?secret={base32Secret}&issuer={name}&digits=6&period=30";
    }
}
