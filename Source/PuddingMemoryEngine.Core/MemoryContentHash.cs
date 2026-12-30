using System.Security.Cryptography;
using System.Text;

namespace PuddingMemoryEngine.Data;

public static class MemoryContentHash
{
    public static string Sha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
