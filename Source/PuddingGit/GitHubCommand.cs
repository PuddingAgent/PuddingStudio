using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PuddingGit;

/// <summary>Only the factory can build a command. No user options, URLs, templates or shell.</summary>
public sealed class GitHubCommand
{
    public const int MaxListFetchLimit = 200;
    public const int MaxPerPage = 100;

    private const string IssueFields = "number,title,state,url";
    private const string PullFields = IssueFields + ",headRefOid";
    private const string IssueListFields = "number,title,state,url,author,labels,assignees,milestone,comments,createdAt,updatedAt";
    private const string IssueDetailFields = IssueListFields + ",body";
    private const string PullListFields = "number,title,state,url,isDraft,headRefName,headRefOid,baseRefName,author,labels,assignees,milestone,comments,createdAt,updatedAt";
    private const string PullDetailFields = PullListFields + ",body,mergeable,statusCheckRollup,reviews,changedFiles,additions,deletions";

    public IReadOnlyList<string> Arguments { get; }

    /// <summary>Optional UTF-8 payload streamed to process stdin (used with --body-file - for writes).</summary>
    public string? StandardInput { get; }

    private GitHubCommand(string[] args, string? standardInput = null)
    {
        Arguments = Array.AsReadOnly(args);
        StandardInput = standardInput;
    }

    internal static bool ValidRepository(string name) => GitHubSecurity.IsValidRepository(name);

    /// <summary>Legacy read-only command factory (preserved for backward compatibility).</summary>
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

    /// <summary>Builds a safe <c>gh auth status</c> probe command (never passes --show-token).</summary>
    public static GitHubCommand AuthStatus(string host = "github.com")
    {
        if (!GitHubSecurity.IsValidHost(host)) throw new ArgumentException("Invalid GitHub host.", nameof(host));
        return new(["auth", "status", "--hostname", host]);
    }

    /// <summary>Builds a filtered, paginated issue list command.</summary>
    public static GitHubCommand ListIssues(string repository, GitHubListQuery? query = null) =>
        BuildListCommand(repository, "issue", IssueListFields, query ?? new GitHubListQuery());

    /// <summary>Builds a filtered, paginated pull request list command.</summary>
    public static GitHubCommand ListPulls(string repository, GitHubListQuery? query = null) =>
        BuildListCommand(repository, "pr", PullListFields, query ?? new GitHubListQuery());

    /// <summary>Builds a detailed issue view command (body, metadata, comments).</summary>
    public static GitHubCommand ViewIssue(string repository, int number)
    {
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        if (number < 1) throw new ArgumentException("Invalid issue number", nameof(number));
        return new(["issue", "view", number.ToString(CultureInfo.InvariantCulture),
            "--repo", "github.com/" + repository, "--json", IssueDetailFields]);
    }

    /// <summary>Builds a detailed pull request view command (body, head/base, checks, reviews, mergeable).</summary>
    public static GitHubCommand ViewPull(string repository, int number)
    {
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        if (number < 1) throw new ArgumentException("Invalid pull request number", nameof(number));
        return new(["pr", "view", number.ToString(CultureInfo.InvariantCulture),
            "--repo", "github.com/" + repository, "--json", PullDetailFields]);
    }

    /// <summary>Builds a controlled <c>gh issue create</c> command. Body is always streamed via stdin (--body-file -).</summary>
    public static GitHubCommand CreateIssue(string repository, GitHubCreateIssueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        var title = GitHubSecurity.ValidateTitle(request.Title);
        var body = GitHubSecurity.ValidateBody(request.Body, GitHubSecurity.MaxIssueBodyLength, required: false);
        var labels = GitHubSecurity.ValidateLabels(request.Labels);
        if (GitHubSecurity.ContainsSecret(title) || GitHubSecurity.ContainsSecret(body))
            throw new ArgumentException(GitHubErrorCodes.SecretDetectedInBody);

        List<string> args = ["issue", "create", "--repo", "github.com/" + repository];
        AddOption(args, "--title", title);
        args.Add("--body-file");
        args.Add("-");
        foreach (var label in labels) AddOption(args, "--label", label);
        return new([.. args], body);
    }

    /// <summary>Builds a controlled <c>gh issue comment</c> command. Body is always streamed via stdin (--body-file -).</summary>
    public static GitHubCommand CreateIssueComment(string repository, int number, GitHubCreateCommentRequest request) =>
        BuildCommentCommand(repository, "issue", number, request);

    /// <summary>Builds a controlled <c>gh pr comment</c> command. Body is always streamed via stdin (--body-file -).</summary>
    public static GitHubCommand CreatePullComment(string repository, int number, GitHubCreateCommentRequest request) =>
        BuildCommentCommand(repository, "pr", number, request);

    /// <summary>Builds a controlled <c>gh pr create</c> command (draft by default). Body is always streamed via stdin (--body-file -).</summary>
    public static GitHubCommand CreatePullRequest(string repository, GitHubCreatePullRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        var title = GitHubSecurity.ValidateTitle(request.Title);
        var body = GitHubSecurity.ValidateBody(request.Body, GitHubSecurity.MaxIssueBodyLength, required: false);
        if (!GitHubSecurity.IsValidBranchName(request.HeadBranch))
            throw new ArgumentException("Invalid head branch.", nameof(request));
        if (!GitHubSecurity.IsValidBranchName(request.BaseBranch))
            throw new ArgumentException("Invalid base branch.", nameof(request));
        if (request.HeadBranch.Equals(request.BaseBranch, StringComparison.Ordinal))
            throw new ArgumentException("Head branch and base branch must differ.", nameof(request));
        var labels = GitHubSecurity.ValidateLabels(request.Labels);
        if (GitHubSecurity.ContainsSecret(title) || GitHubSecurity.ContainsSecret(body))
            throw new ArgumentException(GitHubErrorCodes.SecretDetectedInBody);

        List<string> args =
        [
            "pr", "create",
            "--repo", "github.com/" + repository,
            "--base", request.BaseBranch,
            "--head", request.HeadBranch
        ];
        AddOption(args, "--title", title);
        args.Add("--body-file");
        args.Add("-");
        if (request.Draft) args.Add("--draft");
        foreach (var label in labels) AddOption(args, "--label", label);
        return new([.. args], body);
    }

    internal static (int Skip, int FetchLimit) ComputeFetchWindow(GitHubListQuery query)
    {
        if (query.Page < 1) throw new ArgumentException("Page must be at least 1.", nameof(query));
        if (query.PerPage is < 1 or > MaxPerPage)
            throw new ArgumentException($"PerPage must be between 1 and {MaxPerPage}.", nameof(query));
        long skip = (long)(query.Page - 1) * query.PerPage;
        if (skip >= MaxListFetchLimit)
            throw new ArgumentException("Requested page exceeds maximum list window.", nameof(query));
        int fetchLimit = (int)Math.Min(skip + query.PerPage + 1, MaxListFetchLimit);
        return ((int)skip, fetchLimit);
    }

    private static GitHubCommand BuildListCommand(string repository, string group, string fields, GitHubListQuery query)
    {
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        var (_, fetchLimit) = ComputeFetchWindow(query);

        string state = query.State switch
        {
            GitHubItemStateFilter.Open => "open",
            GitHubItemStateFilter.Closed => "closed",
            GitHubItemStateFilter.Merged when group == "pr" => "merged",
            GitHubItemStateFilter.All => "all",
            _ => throw new ArgumentException("Unsupported state filter for " + group, nameof(query))
        };

        var labels = GitHubSecurity.ValidateLabels(query.Labels);
        var assignee = GitHubSecurity.ValidateAssignee(query.Assignee);
        var search = GitHubSecurity.ValidateSearch(query.Search);
        var effectiveSearch = BuildEffectiveSearch(search, query.Sort, query.Direction);

        List<string> args =
        [
            group, "list",
            "--repo", "github.com/" + repository,
            "--state", state,
            "--limit", fetchLimit.ToString(CultureInfo.InvariantCulture)
        ];
        foreach (var label in labels) AddOption(args, "--label", label);
        if (assignee != null)
        {
            args.Add("--assignee");
            args.Add(assignee);
        }
        if (effectiveSearch != null) AddOption(args, "--search", effectiveSearch);
        args.Add("--json");
        args.Add(fields);
        return new([.. args]);
    }

    private static GitHubCommand BuildCommentCommand(string repository, string group, int number, GitHubCreateCommentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        if (number < 1) throw new ArgumentException("Invalid item number", nameof(number));
        var body = GitHubSecurity.ValidateBody(request.Body, GitHubSecurity.MaxCommentBodyLength, required: true);
        if (GitHubSecurity.ContainsSecret(body))
            throw new ArgumentException(GitHubErrorCodes.SecretDetectedInBody);

        return new([group, "comment", number.ToString(CultureInfo.InvariantCulture),
            "--repo", "github.com/" + repository, "--body-file", "-"], body);
    }

    private static string? BuildEffectiveSearch(string? search, GitHubSortField sort, GitHubSortDirection direction)
    {
        string? sortQualifier = sort switch
        {
            GitHubSortField.Default => null,
            GitHubSortField.Created => direction == GitHubSortDirection.Asc ? "sort:created-asc" : "sort:created-desc",
            GitHubSortField.Updated => direction == GitHubSortDirection.Asc ? "sort:updated-asc" : "sort:updated-desc",
            GitHubSortField.Comments => direction == GitHubSortDirection.Asc ? "sort:comments-asc" : "sort:comments-desc",
            _ => throw new ArgumentException("Unsupported sort field.", nameof(sort))
        };

        if (sortQualifier == null) return search;
        if (string.IsNullOrEmpty(search)) return sortQualifier;
        if (search.Contains("sort:", StringComparison.OrdinalIgnoreCase)) return search;
        return search + " " + sortQualifier;
    }

    // Prevents Go pflag from mistaking values with a leading '-' as short/long flags.
    private static void AddOption(List<string> args, string flag, string value)
    {
        if (value.StartsWith('-'))
        {
            args.Add(flag + "=" + value);
        }
        else
        {
            args.Add(flag);
            args.Add(value);
        }
    }
}

public interface IGitHubCommandExecutor
{
    Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct);
}

public sealed record GitHubOutput(int Exit, string Text, bool Truncated = false, string? ErrorText = null)
{
    internal GitHubExecutable? Executable { get; init; }
    public override string ToString() => $"Exit={Exit}, Truncated={Truncated}";
}

public sealed class GitHubCommandExecutor : IGitHubCommandExecutor
{
    private const int MaxStderrBytes = 65_536;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    internal Func<GitHubExecutable?> ResolveExecutable { get; init; } = GitHubExecutable.Resolve;

    public async Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(1) ||
            limits.MaxBytes is < 256 or > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(limits));
        ct.ThrowIfCancellationRequested();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);

        // Never run in a checkout. Only gh itself uses the local login, without caller-provided tokens.
        var executable = ResolveExecutable() ?? throw new GitReadException(GitHubErrorCodes.GhUnavailable);
        var info = new ProcessStartInfo(executable.FileName)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };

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

        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception) { throw new GitReadException(GitHubErrorCodes.GhUnavailable); }

        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        bool stderrOverflow = false;
        async Task<byte[]> ReadAsync(Stream stream, int max, bool isStderr)
        {
            var buffer = new byte[8192];
            using var result = new MemoryStream();
            int remaining = max;
            int count;
            while ((count = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                result.Write(buffer, 0, Math.Min(count, remaining + 1));
                if (count > remaining)
                {
                    if (isStderr) stderrOverflow = true;
                    Stop();
                    break;
                }
                remaining -= count;
            }
            return result.ToArray();
        }

        async Task WriteStdinAsync()
        {
            try
            {
                if (command.StandardInput != null)
                {
                    var payload = Utf8NoBom.GetBytes(command.StandardInput);
                    await process.StandardInput.BaseStream.WriteAsync(payload, deadline.Token);
                    await process.StandardInput.BaseStream.FlushAsync(deadline.Token);
                }
            }
            catch (IOException)
            {
                // Process may exit early before consuming stdin; exit code and stderr capture the reason.
            }
            finally
            {
                try { process.StandardInput.Close(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            }
        }

        try
        {
            using var cancel = deadline.Token.Register(Stop);
            var stdinTask = WriteStdinAsync();
            var stdoutTask = ReadAsync(process.StandardOutput.BaseStream, limits.MaxBytes, isStderr: false);
            var stderrTask = ReadAsync(process.StandardError.BaseStream, MaxStderrBytes, isStderr: true);
            await Task.WhenAll(stdinTask, stdoutTask, stderrTask, process.WaitForExitAsync(deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            if (stderrOverflow) throw new GitReadException("gh_read_failed");

            var stdoutBytes = await stdoutTask;
            bool truncated = stdoutBytes.Length > limits.MaxBytes;
            var stdoutText = Encoding.UTF8.GetString(stdoutBytes, 0, Math.Min(stdoutBytes.Length, limits.MaxBytes));

            var stderrBytes = await stderrTask;
            string? redactedStderr = stderrBytes.Length == 0
                ? null
                : GitHubSecurity.Redact(Encoding.UTF8.GetString(stderrBytes, 0, Math.Min(stderrBytes.Length, MaxStderrBytes)));

            return new GitHubOutput(process.ExitCode, stdoutText, truncated, redactedStderr)
            {
                Executable = executable
            };
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new GitReadException(GitHubErrorCodes.GhTimeout);
        }
        finally { Stop(); }
    }
}
