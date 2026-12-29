using System.Text.RegularExpressions;

namespace PuddingGit;

internal static class GitArguments
{
    internal static bool Branch(string? name) => name is { Length: > 0 and <= 128 } and not ("HEAD" or "@") &&
        !name.StartsWith('-') && !name.EndsWith('.') && !name.Contains("..") &&
        name.All(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '.') &&
        name.Split('/').All(s => s.Length > 0 && !s.StartsWith('.') &&
            !s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));

    internal static bool Remote(string? name) => name is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') &&
        !name.Contains("..") && !name.EndsWith('.') && !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);

    internal static bool Url(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 2048 || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            url.IndexOfAny(['\\', '?', '#', '%']) >= 0 || GitHubReader.Redact(url) != url) return false;
        if (url.StartsWith("git@", StringComparison.Ordinal))
        {
            int colon = url.IndexOf(':');
            return colon > 4 && Uri.CheckHostName(url[4..colon]) != UriHostNameType.Unknown &&
                ValidRemotePath(url[(colon + 1)..]);
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("ssh" or "https") ||
            !url.StartsWith(parsed.Scheme + "://", StringComparison.OrdinalIgnoreCase) ||
            parsed.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return false;
        int slash = url.IndexOf('/', parsed.Scheme.Length + 3);
        if (slash < 0 || !ValidRemotePath(url[(slash + 1)..])) return false;
        // HTTPS userinfo may be just a token. Only SSH permits a plain login name.
        return !url[..slash].Contains('@') || (parsed.Scheme == "ssh" && Remote(parsed.UserInfo) &&
            url[..slash].Count(c => c == '@') == 1);
    }

    private static bool ValidRemotePath(string path) =>
        path.TrimEnd('/').Split('/').All(s => s.Length > 0 && s is not ("." or "..") &&
            s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+'));

    internal static bool RelativeFile(string? path) => path is { Length: > 0 and <= 1024 } &&
        path.Split('/').All(Segment);

    internal static bool Segment(string name) => name.Length is > 0 and <= 255 && !name.StartsWith('-') &&
        name.Trim() == name && !name.EndsWith('.') && !name.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
        !name.Any(char.IsControl) && name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !Regex.IsMatch(name, @"\A(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Check each existing ancestor before descending. Deleted tracked paths are legitimate.
    internal static bool LocalFile(string root, string path)
    {
        if (!RelativeFile(path)) return false;
        var current = root;
        foreach (string part in path.Split('/'))
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if ((attributes & FileAttributes.Directory) != 0 && Path.Exists(Path.Combine(current, ".git")))
                    return false;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }
        return !Directory.Exists(current);
    }
}
