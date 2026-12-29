namespace PuddingGit;

public sealed record GitRemote(string Name, string? FetchUrl, string? PushUrl, string? GitHubRepository, bool IsDefaultGitHub);

public sealed partial class GitRepository
{
    public async Task<GitList<GitRemote>> RemotesAsync(CancellationToken ct = default)
    {
        var config = await _git.RunAsync(ct, "config", "--local", "--no-includes", "--null",
            "--get-regexp", @"^remote\..*\.(url|pushurl|fetch)$");
        if (!config.Truncated && config.Exit is not (0 or 1)) throw new GitReadException("git_read_failed");
        var urls = new Dictionary<string, (string? Fetch, string? Push, int Count)>(StringComparer.Ordinal);
        foreach (var entry in config.Text.Split('\0').SkipLast(1))
        {
            int split = entry.IndexOf('\n');
            if (split < 0) continue;
            var key = entry[..split];
            int last = key.LastIndexOf('.');
            if (last <= 7) continue;
            var name = key[7..last];
            var value = entry[(split + 1)..];
            var row = urls.GetValueOrDefault(name);
            switch (key[(last + 1)..])
            {
                case "url": row.Fetch ??= value; row.Count++; break;
                case "pushurl": row.Push ??= value; break;
            }
            urls[name] = row;
        }

        static string? Display(string? value) => value == null ? null :
            GitArguments.Url(value) ? GitHubReader.Redact(value) : "[redacted]";

        List<GitRemote> result = [];
        foreach (var (name, row) in urls)
        {
            var github = row.Count == 1 && !config.Truncated ? GitHubName(row.Fetch!) : null;
            result.Add(new(GitHubReader.Redact(name), Display(row.Fetch), Display(row.Push),
                github, github != null && name == "origin"));
        }
        return new(result, config.Truncated);
    }
}
