using System.Text;
using System.Text.RegularExpressions;

namespace PuddingRuntime.Tools.Security.Crypto;

internal static class ScanRules
{
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));

    private const string Assign = """["']?\s*[:=]\s*""";
    private const string Literal = """(?:["'][^"']+["']|[A-Za-z0-9+/_.!@-]{6,})""";
    private const string FixedBytes = """(?:["'][^"']*["']|(?:Encoding\.\w+\.GetBytes|Convert\.From(?:Base64|Hex)String)\(\s*["']|(?:new\s+)?byte\s*\[\d*\]\s*\{?\s*\d*|\[\s*\d+)""";
    private static readonly Regex PrivateKey = Pattern(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----");
    private static readonly Regex Token = Pattern(
        @"\b(?:gh[pousr]_|github_pat_|sk-|xox[baprs]-|AKIA|Bearer\s+)[A-Za-z0-9_./+-]{8,}|\beyJ[\w-]+\.[\w-]+\.[\w-]+");
    private static readonly Regex Password = Pattern(@"\b[a-z0-9_]*(?:password|passwd|pwd|passphrase)\b" + Assign + Literal);
    private static readonly Regex AssignedToken = Pattern(
        @"\b(?:[a-z0-9_]*(?:token|secret)|api[_-]?key|access[_-]?key)\b" + Assign + Literal);
    private static readonly Regex Candidate = Pattern("""["']([a-z0-9_+/=-]{24,})["']""");
    private static readonly Regex FixedIv = Pattern(@"\b(?:iv|nonce|initialization_?vector)\b" + Assign + FixedBytes);
    private static readonly Regex FixedKey = Pattern(@"\b(?:(?:aes|secret|encryption|cipher)_?)?key\b" + Assign + FixedBytes);
    private static readonly (string Rule, Regex Regex)[] Weak =
    [
        ("md5", Pattern(@"\bMD5(?:CryptoServiceProvider|Managed|Digest)?\b")),
        ("sha1", Pattern(@"\bSHA-?1(?:CryptoServiceProvider|Managed|Digest)?\b")),
        ("des", Pattern(@"\bDES(?:CryptoServiceProvider|Managed)?\b")),
        ("rc4", Pattern(@"\b(?:RC4|ARC4|ARCFOUR)\b")),
        ("fixed_iv", FixedIv),
        ("hardcoded_key", FixedKey)
    ];

    public static IEnumerable<string> Match(string line, bool secrets)
    {
        if (string.IsNullOrWhiteSpace(line))
            yield break;
        if (!secrets)
        {
            foreach (var (rule, regex) in Weak)
                if (regex.IsMatch(line))
                    yield return rule;
            yield break;
        }
        if (PrivateKey.IsMatch(line))
            yield return "private_key";
        if (Password.IsMatch(line))
            yield return "password";
        if (Token.IsMatch(line) || AssignedToken.IsMatch(line))
            yield return "token";
        else if (Candidate.Matches(line).Any(m => HighEntropy(m.Groups[1].Value)))
            yield return "high_entropy_literal";
    }

    private static bool HighEntropy(string value)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        foreach (char c in value)
            counts[(byte)c]++;
        return Shannon(counts, value.Length) >= 4.3;
    }

    public static double Shannon(ReadOnlySpan<int> counts, int total)
    {
        double bits = 0;
        foreach (var count in counts)
        {
            if (count == 0) continue;
            double p = (double)count / total;
            bits -= p * Math.Log2(p);
        }
        return bits;
    }

    // Never show a private-key block or a credential-bearing line in external tool output.
    public static string Redact(string output)
    {
        var result = new StringBuilder();
        bool inKey = false;
        foreach (var line in output.Split('\n'))
        {
            inKey |= PrivateKey.IsMatch(line);
            if (inKey || Match(line, true).Any() || FixedKey.IsMatch(line))
                result.AppendLine("[redacted]");
            else
                result.AppendLine(line.TrimEnd('\r'));
            if (line.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("-----END ", StringComparison.OrdinalIgnoreCase))
                inKey = false;
        }
        return result.ToString();
    }
}
