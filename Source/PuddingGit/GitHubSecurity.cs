using System.Text;
using System.Text.RegularExpressions;

namespace PuddingGit;

/// <summary>Bidirectional redaction, outbound secret scanning, and strict input validation for GitHub commands.</summary>
public static class GitHubSecurity
{
    public const int MaxIssueBodyLength = 65_536;
    public const int MaxCommentBodyLength = 8_000;
    public const int MaxTitleLength = 256;
    public const int MaxSearchLength = 256;
    public const int MaxLabelLength = 50;
    public const int MaxLabelCount = 20;
    public const int MaxBranchLength = 128;

    private static readonly Regex RepositoryName = new(
        @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex GitHubLogin = new(
        @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex HostName = new(
        @"\A[A-Za-z0-9](?:[A-Za-z0-9.-]{0,98}[A-Za-z0-9])?\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex ScopeToken = new(
        @"\A[A-Za-z0-9:_-]{1,64}\z",
        RegexOptions.CultureInvariant);

    // NonBacktracking guarantees linear-time matching with zero ReDoS risk.
    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN\s+(?:[A-Z0-9 ]+\s+)?PRIVATE KEY-----[\s\S]*?-----END\s+(?:[A-Z0-9 ]+\s+)?PRIVATE KEY-----|-----BEGIN\s+(?:[A-Z0-9 ]+\s+)?PRIVATE KEY-----",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Case-sensitive prefixes for cloud keys to avoid false positives on ordinary lowercase text.
    private static readonly Regex CaseSensitiveSecretPattern = new(
        @"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b|\bAIza[0-9A-Za-z_-]{35}\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SecretPattern = new(
        @"(?:gh[pousr]_|github_pat_)[a-z0-9_]+|\bsk-[A-Za-z0-9_-]{20,}\b|\bxox[baprs]-[A-Za-z0-9-]{10,}\b|(?:bearer\s+|(?:token|authorization|api[_-]?key)\s*[:=]\s*(?:bearer\s+)?)[^\s,;]+|https?://[^\s/]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var withoutKeys = PrivateKeyBlock.Replace(value, "[redacted]");
        var withoutCloudKeys = CaseSensitiveSecretPattern.Replace(withoutKeys, "[redacted]");
        return SecretPattern.Replace(withoutCloudKeys, "[redacted]");
    }

    public static bool ContainsSecret(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        return PrivateKeyBlock.IsMatch(value) || CaseSensitiveSecretPattern.IsMatch(value) || SecretPattern.IsMatch(value);
    }

    public static bool IsValidRepository(string? name) =>
        !string.IsNullOrEmpty(name) && RepositoryName.IsMatch(name) && !ContainsSecret(name);

    internal static bool IsValidHost(string? host) =>
        !string.IsNullOrEmpty(host) && HostName.IsMatch(host) && !host.Contains("..", StringComparison.Ordinal);

    internal static bool IsValidLogin(string? login) =>
        !string.IsNullOrEmpty(login) && GitHubLogin.IsMatch(login);

    internal static bool IsValidScope(string? scope) =>
        !string.IsNullOrEmpty(scope) && ScopeToken.IsMatch(scope);

    internal static bool IsValidBranchName(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > MaxBranchLength) return false;
        if (branch[0] is '-' or '/' or '.' || branch[^1] is '/' or '.') return false;
        if (branch.EndsWith(".lock", StringComparison.Ordinal)) return false;
        if (branch.Contains("..", StringComparison.Ordinal) ||
            branch.Contains("@{", StringComparison.Ordinal) ||
            branch.Contains("//", StringComparison.Ordinal)) return false;
        foreach (char c in branch)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
                return false;
        }
        return !ContainsSecret(branch);
    }

    internal static string ValidateTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title is required.", nameof(title));
        var trimmed = title.Trim();
        if (trimmed.Length > MaxTitleLength || trimmed.Any(char.IsControl))
            throw new ArgumentException("Invalid title.", nameof(title));
        return trimmed;
    }

    internal static string ValidateBody(string? body, int maxLength, bool required)
    {
        if (body == null)
        {
            if (required) throw new ArgumentException("Body is required.", nameof(body));
            return string.Empty;
        }
        if (required && string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("Body is required.", nameof(body));
        if (body.Length > maxLength || body.Contains('\0'))
            throw new ArgumentException("Invalid body.", nameof(body));
        return body;
    }

    internal static string[] ValidateLabels(IReadOnlyList<string>? labels)
    {
        if (labels == null || labels.Count == 0) return [];
        if (labels.Count > MaxLabelCount)
            throw new ArgumentException("Too many labels.", nameof(labels));
        var result = new List<string>(labels.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in labels)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Invalid label.", nameof(labels));
            var trimmed = raw.Trim();
            if (trimmed.Length > MaxLabelLength || trimmed.Any(char.IsControl) || trimmed.Contains(',') || ContainsSecret(trimmed))
                throw new ArgumentException("Invalid label.", nameof(labels));
            if (seen.Add(trimmed)) result.Add(trimmed);
        }
        return [.. result];
    }

    internal static string? ValidateAssignee(string? assignee)
    {
        if (assignee == null) return null;
        var trimmed = assignee.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Equals("@me", StringComparison.Ordinal)) return "@me";
        if (!IsValidLogin(trimmed))
            throw new ArgumentException("Invalid assignee.", nameof(assignee));
        return trimmed;
    }

    internal static string? ValidateSearch(string? search)
    {
        if (search == null) return null;
        var trimmed = search.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Length > MaxSearchLength || trimmed.Any(char.IsControl) || ContainsSecret(trimmed))
            throw new ArgumentException("Invalid search query.", nameof(search));
        return trimmed;
    }

    internal static (string Text, bool Truncated) TruncateUtf8(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return (value, false);

        int byteCount = 0;
        int charIndex = 0;
        while (charIndex < value.Length)
        {
            int step = char.IsHighSurrogate(value[charIndex]) && charIndex + 1 < value.Length &&
                       char.IsLowSurrogate(value[charIndex + 1]) ? 2 : 1;
            int runeBytes = Encoding.UTF8.GetByteCount(value.AsSpan(charIndex, step));
            if (byteCount + runeBytes > maxBytes) break;
            byteCount += runeBytes;
            charIndex += step;
        }
        return (value[..charIndex], true);
    }
}
