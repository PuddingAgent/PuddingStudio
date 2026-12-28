using System.Text.RegularExpressions;

namespace PuddingDeliverables;

public sealed record DeliverableCandidate(string Path, bool IsExternal);

/// <summary>Extract untrusted candidates only. Local paths still require workspace authorization.</summary>
public static partial class DeliverablePathExtractor
{
    public static IEnumerable<DeliverableCandidate> Extract(string markdown)
    {
        var fenced = false;
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } line)
        {
            if (line.TrimStart().StartsWith("~~~") || line.TrimStart().StartsWith("```"))
            {
                fenced = !fenced;
                continue;
            }
            if (fenced) continue;
            foreach (Match match in Tokens().Matches(line))
            {
                bool marked = match.Groups["marked"].Success;
                var value = marked ? match.Groups["marked"].Value.Trim().Trim('<', '>')
                    : match.Value.TrimEnd('.', ',', ';', ':', '!', '?');
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    yield return new(value, true);
                    continue;
                }
                var fileRef = value.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
                if (fileRef)
                {
                    value = value[5..];
                    if (value.StartsWith("///")) value = value[2..];
                    if (value.StartsWith('/') && Drive().IsMatch(value[1..])) value = value[1..];
                }
                var path = Uri.UnescapeDataString(value.Split('?', '#')[0]).Replace('\\', '/');
                if (path.Length == 0 || path.StartsWith("//") || path.Any(char.IsControl) ||
                    path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/admin/", StringComparison.OrdinalIgnoreCase) ||
                    (!Drive().IsMatch(path) && path.Contains(':'))) continue;
                var known = DeliverableMediaCatalog.Classify(path).Kind != "binary" ||
                    Path.GetExtension(path).ToLowerInvariant() is ".doc" or ".xls" or ".ppt" or ".exe" or ".msi" or ".svg";
                if (fileRef || known || path.EndsWith('/') || (marked && (path.Contains('/') || Path.HasExtension(path))))
                    yield return new(path, false);
            }
        }
    }

    [GeneratedRegex(@"^[a-z]:[\\/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Drive();

    // Consume the entire link (including its label) and inline code before looking for bare paths.
    [GeneratedRegex("""\[[^\]\r\n]{0,1024}\]\((?<marked>[^)\r\n]{1,2048})\)|`(?<marked>[^`\r\n]{1,2048})`|(?<![^\s，。；：、（【“"'(<])(?:(?:file:///)?[a-z]:[\\/][^:\r\n<>`"'|?*，。！？；：、【】“”]{1,1024}?\.[a-z0-9]{1,12}(?=$|[\s,.;:!?，。！？；：、）】”"')>])|[^\s<>`"'|*,，。！？；：、（）【】“”()\[\]]{1,2048})""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex Tokens();
}
