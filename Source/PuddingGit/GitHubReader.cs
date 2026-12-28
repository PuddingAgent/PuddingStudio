using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingGit;

public sealed record GitHubPage<T>(bool Available, IReadOnlyList<T> Items)
{
    public static GitHubPage<T> Unavailable { get; } = new(false, []);
}

public sealed record GitHubItem(int Number, string Title, string State, string Url, string? HeadCommit,
    IReadOnlyList<GitHubCheck>? Checks);
public sealed record GitHubCheck(string Name, string Status, string? Conclusion);
public sealed record GitHubRun(long Id, string Name, string Status, string? Conclusion, string HeadCommit);

public sealed class GitHubReader(IGitHubCommandExecutor executor, GitReadLimits? limits = null)
{
    private readonly GitReadLimits _limits = limits ?? GitReadLimits.Default;
    private static readonly Regex Secret = new(
        @"(?:gh[pousr]_|github_pat_)[a-z0-9_]+|(?:bearer\s+|(?:token|authorization|api[_-]?key)\s*[:=]\s*(?:bearer\s+)?)[^\s,;]+|https?://[^\s/]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Redact(string value) => Secret.Replace(value, "[redacted]");

    public Task<GitHubPage<GitHubItem>> IssuesAsync(string repository, int? number = null,
        CancellationToken ct = default) => ItemsAsync(repository, "issue", number, ct);

    public Task<GitHubPage<GitHubItem>> PullsAsync(string repository, int? number = null,
        CancellationToken ct = default) => ItemsAsync(repository, "pr", number, ct);

    private Task<GitHubPage<GitHubItem>> ItemsAsync(string repository, string group, int? number, CancellationToken ct)
    {
        var command = GitHubCommand.Create(repository, group, number == null ? "list" : "view", number);
        return ReadAsync(command, number != null, item =>
        {
            int id = item.GetProperty("number").GetInt32();
            var path = group == "pr" ? "pull" : "issues";
            var url = $"https://github.com/{repository}/{path}/{id}";
            // Do not follow redirects, trust arbitrary URLs, or attach a PR as an issue.
            if (id < 1 || (number != null && number != id) ||
                !url.Equals(item.GetProperty("url").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new JsonException();

            string? head = null;
            GitHubCheck[]? checks = null;
            if (group == "pr")
            {
                head = item.GetProperty("headRefOid").GetString();
                if (!GitRepository.IsCommitId(head)) throw new JsonException();
                // A single PR response binds checks to the exact head, including legacy status contexts.
                if (number != null)
                    checks = item.GetProperty("statusCheckRollup").EnumerateArray().Select(check =>
                        check.TryGetProperty("context", out _)
                            ? new GitHubCheck(Field(check, "context"), Field(check, "state"), null)
                            : new GitHubCheck(Field(check, "name"), Field(check, "status"), Optional(check, "conclusion")))
                        .ToArray();
            }
            return new GitHubItem(id, Field(item, "title"), Field(item, "state"), url, head, checks);
        }, ct);
    }

    public Task<GitHubPage<GitHubRun>> RunsAsync(string repository, string commit, CancellationToken ct = default) =>
        ReadAsync(GitHubCommand.Create(repository, "run", "list", commit: commit), false, item =>
        {
            if (!commit.Equals(item.GetProperty("headSha").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new JsonException();
            return new GitHubRun(item.GetProperty("databaseId").GetInt64(), Optional(item, "workflowName") ?? "",
                Field(item, "status"), Optional(item, "conclusion"), commit);
        }, ct);

    private static string Field(JsonElement item, string name) => Optional(item, name) ?? throw new JsonException();
    private static string? Optional(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property) && property.GetString() is { } text ? Redact(text) : null;

    private async Task<GitHubPage<T>> ReadAsync<T>(GitHubCommand command, bool single, Func<JsonElement, T> map,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var output = await executor.ExecuteAsync(command, _limits, ct);
            if (output.Exit != 0 || output.Truncated || Encoding.UTF8.GetByteCount(output.Text) > _limits.MaxBytes)
                return GitHubPage<T>.Unavailable;
            using var json = JsonDocument.Parse(output.Text);
            var root = json.RootElement;
            return new(true, single ? [map(root)] : root.EnumerateArray().Take(100).Select(map).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException or TimeoutException or
            System.ComponentModel.Win32Exception || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return GitHubPage<T>.Unavailable;
        }
    }
}
