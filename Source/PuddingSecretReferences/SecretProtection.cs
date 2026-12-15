using System.Security.Cryptography;
using System.Text;

namespace PuddingSecretReferences;

/// <summary>Protect one purpose's payloads. A failed read must never produce a replacement key.</summary>
public interface ISecretProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(ReadOnlySpan<byte> protectedPayload);
}

public static class SecretProtection
{
    // Both strings are part of the existing Windows DPAPI format.
    public const string BootstrapPurpose = "PuddingAgent.BootstrapCredentials.v1";
    public const string VaultPurpose = "PuddingAgent.SecretStore.v1";

    public static ISecretProtector Create(string purpose)
    {
        if (OperatingSystem.IsWindows()) return new DpapiSecretProtector(purpose);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("No secret protector for this OS.");

        var directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        var path = string.IsNullOrEmpty(directory)
            ? Environment.GetEnvironmentVariable("PUDDING_PROTECTION_KEY_FILE")
            : Path.Combine(directory, "pudding.key");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Configure the pudding.key service credential or an absolute PUDDING_PROTECTION_KEY_FILE path.");
        return new LinuxSecretProtector(path, purpose)
        {
            SystemdCredential = directory != null && Path.GetFullPath(path).StartsWith("/run/credentials/", StringComparison.Ordinal)
        };
    }
}

public sealed class DpapiSecretProtector(string purpose = SecretProtection.VaultPurpose) : ISecretProtector
{
    private readonly byte[] _entropy = Encoding.UTF8.GetBytes(purpose);

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var copy = plaintext.ToArray();
        try { return ProtectedData.Protect(copy, _entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedPayload)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Unprotect(protectedPayload.ToArray(), _entropy, DataProtectionScope.CurrentUser);
    }
}

/// <summary>Linux service credentials supply 32 random bytes outside DataRoot. No auto-generation on read failure.</summary>
public sealed class LinuxSecretProtector(string keyFile, string purpose) : ISecretProtector
{
    internal bool SystemdCredential { get; init; }
    private const int NonceSize = 12, TagSize = 16, HeaderSize = 1 + NonceSize + TagSize;
    private const byte Version = 1;
    private readonly byte[] _context = Encoding.UTF8.GetBytes(purpose);

    private AesGcm OpenCipher()
    {
        using var file = File.OpenRead(keyFile);
        if (!OperatingSystem.IsWindows())
        {
            // systemd uses root:root 0440 with an ACL for the unit user. The group bits
            // represent the ACL mask, not read access for the owning group.
            var mode = File.GetUnixFileMode(file.SafeFileHandle);
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var unitAcl = SystemdCredential && mode == (UnixFileMode.UserRead | UnixFileMode.GroupRead);
            if (!unitAcl && (mode & ~ownerOnly) != 0)
                throw new UnauthorizedAccessException("The protection key must be private to the service account.");
        }
        if (file.Length != 32) throw new CryptographicException("Expected a 32-byte service credential.");
        Span<byte> secret = stackalloc byte[32];
        Span<byte> key = stackalloc byte[32];
        try
        {
            file.ReadExactly(secret);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, ReadOnlySpan<byte>.Empty, _context);
            return new AesGcm(key, TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        using var cipher = OpenCipher();
        var result = new byte[HeaderSize + plaintext.Length];
        result[0] = Version;
        var nonce = result.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        cipher.Encrypt(nonce, plaintext, result.AsSpan(HeaderSize), result.AsSpan(1 + NonceSize, TagSize), result.AsSpan(0, 1));
        return result;
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedPayload)
    {
        if (protectedPayload.Length < HeaderSize || protectedPayload[0] != Version)
            throw new CryptographicException("Unknown or truncated secret envelope.");
        using var cipher = OpenCipher();
        var plaintext = new byte[protectedPayload.Length - HeaderSize];
        cipher.Decrypt(protectedPayload.Slice(1, NonceSize), protectedPayload[HeaderSize..],
            protectedPayload.Slice(1 + NonceSize, TagSize), plaintext, protectedPayload[..1]);
        return plaintext;
    }
}
