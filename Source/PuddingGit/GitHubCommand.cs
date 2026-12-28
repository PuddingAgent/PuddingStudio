using System.Globalization;
using System.Text.RegularExpressions;

namespace PuddingGit;

/// <summary>Only the factory can build a command. No user options, URLs, templates or shell.</summary>
public sealed class GitHubCommand
{
    private static readonly Regex RepositoryName = new(
        @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z",
        RegexOptions.CultureInvariant);
    private const string IssueFields = "number,title,state,url";
    private const string PullFields = IssueFields + ",headRefOid";
    public IReadOnlyList<string> Arguments { get; }

    private GitHubCommand(string[] args) => Arguments = Array.AsReadOnly(args);

    internal static bool ValidRepository(string name) =>
        RepositoryName.IsMatch(name) && GitHubReader.Redact(name) == name;

    public static GitHubCommand Create(string repository, string group, string action,
        int? number = null, string? commit = null)
    {
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository");
        string[] options = (group, action, number, commit) switch
        {
            ("issue", "list", null, null) => ["--state", "all", "--limit", "100", "--json", IssueFields],
            ("pr", "list", null, null) => ["--state", "all", "--limit", "100", "--json", PullFields],
            ("issue", "view", > 0, null) => [number.Value.ToString(CultureInfo.InvariantCulture), "--json", IssueFields],
            ("pr", "view", > 0, null) => [number.Value.ToString(CultureInfo.InvariantCulture), "--json", PullFields + ",statusCheckRollup"],
            ("run", "list", null, not null) when GitRepository.IsCommitId(commit) =>
                ["--commit", commit, "--limit", "100", "--json", "databaseId,workflowName,status,conclusion,headSha"],
            _ => throw new ArgumentException("Unsupported GitHub command")
        };
        return new([group, action, "--repo", "github.com/" + repository, .. options]);
    }
}

public interface IGitHubCommandExecutor
{
    Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct);
}

public sealed record GitHubOutput(int Exit, string Text, bool Truncated = false)
{
    public override string ToString() => $"Exit={Exit}, Truncated={Truncated}";
}

public sealed class GitHubCommandExecutor : IGitHubCommandExecutor
{
    public async Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct)
    {
        // Never run in a checkout. Only gh itself uses the local login, without caller-provided tokens.
        var result = await RestrictedProcess.RunAsync("gh", AppContext.BaseDirectory, limits, info =>
        {
            foreach (var key in info.Environment.Keys.Where(k =>
                         k.StartsWith("GH_", StringComparison.OrdinalIgnoreCase) ||
                         k.StartsWith("GITHUB_", StringComparison.OrdinalIgnoreCase) ||
                         k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["GH_PROMPT_DISABLED"] = "1";
            info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
            info.Environment["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
            info.Environment["GH_HOST"] = "github.com";
            info.Environment["GH_PAGER"] = "";
            foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        }, ct);
        return new(result.Exit, result.Text, result.Truncated);
    }
}
