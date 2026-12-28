using PuddingGit;

namespace PuddingPlatform.Services;

internal sealed record RepositoryHit(string Kind, string Id, string Title, string? Url, string? Commit);

internal sealed record RepositoryResults(bool Available, bool IssuesAvailable, bool PullsAvailable,
    IReadOnlyList<RepositoryHit> Items, bool Truncated);

internal static class WorkspaceRepositorySearch
{
    // Global search text can contain private workspace data. Never forward it to a remote search API.
    internal static async Task<RepositoryResults> SearchAsync(GitWorkspace ws, GitRepository git,
        GitHubReader github, string? origin, string query, CancellationToken ct)
    {
        var commits = await git.SearchAsync(query, ct: ct);
        List<RepositoryHit> hits = commits.Items.Select(c =>
            new RepositoryHit("commit", c.Commit, ws.Display(GitHubReader.Redact(c.Subject)), null, c.Commit)).ToList();
        bool truncated = commits.Truncated || commits.HasMore;
        if (origin == null) return new(true, false, false, hits, truncated);

        int? number = query.StartsWith('#') && int.TryParse(query.AsSpan(1), out var n) && n > 0 ? n : null;
        var pages = await Task.WhenAll(github.IssuesAsync(origin, number, ct), github.PullsAsync(origin, number, ct));
        Add("issue", pages[0]);
        Add("pr", pages[1]);
        return new(true, pages[0].Available, pages[1].Available, hits, truncated);

        void Add(string kind, GitHubPage<GitHubItem> page)
        {
            truncated |= page.Items.Count >= 100;
            foreach (var item in page.Items)
            {
                string title = ws.Display(item.Title);
                if (number != null || title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Number.ToString() == query)
                    hits.Add(new(kind, item.Number.ToString(), title, item.Url, item.HeadCommit));
            }
        }
    }
}
