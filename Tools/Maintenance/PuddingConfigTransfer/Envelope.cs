using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PuddingConfigTransfer;

internal sealed record ProviderConfigPackage(JsonObject Llm, JsonObject Voice, JsonObject Agent, JsonObject Bindings,
    Dictionary<string, string> Secrets);

internal static class TransferEnvelope
{
    private static ReadOnlySpan<byte> Magic => "PUDCFG01"u8;
    private const int Salt = 16, Nonce = 12, Tag = 16;
    private const int Header = 8 + Salt + Nonce + Tag;

    private static AesGcm Cipher(string password, ReadOnlySpan<byte> salt)
    {
        if (password.Length < 16) throw new InvalidDataException("Use at least 16 characters.");
        Span<byte> key = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, salt, key, 600_000, HashAlgorithmName.SHA256);
            return new AesGcm(key, Tag);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static byte[] Seal(ProviderConfigPackage package, string password)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(package);
        try
        {
            var data = new byte[Header + raw.Length];
            Magic.CopyTo(data);
            RandomNumberGenerator.Fill(data.AsSpan(8, Salt + Nonce));
            using var cipher = Cipher(password, data.AsSpan(8, Salt));
            cipher.Encrypt(data.AsSpan(8 + Salt, Nonce), raw, data.AsSpan(Header),
                data.AsSpan(Header - Tag, Tag), Magic);
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public static ProviderConfigPackage Open(byte[] data, string password)
    {
        if (data.Length <= Header || !data.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("Unsupported package.");
        var raw = new byte[data.Length - Header];
        try
        {
            using var cipher = Cipher(password, data.AsSpan(8, Salt));
            cipher.Decrypt(data.AsSpan(8 + Salt, Nonce), data.AsSpan(Header),
                data.AsSpan(Header - Tag, Tag), raw, Magic);
            return JsonSerializer.Deserialize<ProviderConfigPackage>(raw) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
}
