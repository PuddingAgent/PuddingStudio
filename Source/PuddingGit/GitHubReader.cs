using System.ComponentModel;
using System.Globalization;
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
    private const int MaxDetailComments = 30;
    private const int MaxReadBodyBytes = 64 * 1024;
    private const int MaxReadCommentBytes = 8 * 1024;

    private static readonly Regex AuthAccountRegex = new(
        @"Logged\s+in\s+to\s+(?<host>[A-Za-z0-9.-]+)\s+(?:account|as)\s+(?<account>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex AuthFailedAccountRegex = new(
        @"Failed\s+to\s+log\s+in\s+to\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex TokenScopesRegex = new(
        @"Token\s+scopes\s*:\s*(?<scopes>[^\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RetryAfterRegex = new(
        @"retry[- ]after\s*[:=]\s*(?<seconds>\d{1,6})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly GitReadLimits _limits = limits ?? GitReadLimits.Default;

    public static string Redact(string value) => GitHubSecurity.Redact(value);

    // ===== Legacy read methods (preserved for backward compatibility) =====

    public Task<GitHubPage<GitHubItem>> IssuesAsync(string repository, int? number = null,
        CancellationToken ct = default) => ItemsAsync(repository, "issue", number, ct);

    public Task<GitHubPage<GitHubItem>> PullsAsync(string repository, int? number = null,
        CancellationToken ct = default) => ItemsAsync(repository, "pr", number, ct);

    public Task<GitHubPage<GitHubRun>> RunsAsync(string repository, string commit, CancellationToken ct = default) =>
        ReadAsync(GitHubCommand.Create(repository, "run", "list", commit: commit), false, item =>
        {
            if (!commit.Equals(item.GetProperty("headSha").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new JsonException();
            return new GitHubRun(item.GetProperty("databaseId").GetInt64(), Optional(item, "workflowName") ?? "",
                Field(item, "status"), Optional(item, "conclusion"), commit);
        }, ct);

    // ===== Enhanced status probe =====

    public async Task<GitHubAuthStatus> AuthStatusAsync(string host = "github.com", CancellationToken ct = default)
    {
        var command = GitHubCommand.AuthStatus(host);
        ct.ThrowIfCancellationRequested();
        try
        {
            var output = await executor.ExecuteAsync(command, _limits, ct);
            var combined = CombineOutput(output);

            if (output.Exit == 0)
            {
                var parsed = ParseAuthStatus(combined, host);
                if (parsed.Authenticated) return parsed;
                return new GitHubAuthStatus(true, false, host, null, [], GitHubErrorCodes.GhNotAuthenticated);
            }

            var (errorCode, _) = ClassifyFailure(output, isPullCreate: false);
            var statusError = errorCode is GitHubErrorCodes.GhRateLimited or GitHubErrorCodes.GhTimeout
                ? errorCode
                : GitHubErrorCodes.GhNotAuthenticated;
            return new GitHubAuthStatus(true, false, host, null, [], statusError);
        }
        catch (Exception ex) when (IsHandledExecutionException(ex, ct))
        {
            ct.ThrowIfCancellationRequested();
            var code = ClassifyException(ex);
            bool installed = code != GitHubErrorCodes.GhUnavailable;
            return new GitHubAuthStatus(installed, false, host, null, [], code);
        }
    }

    // ===== Enhanced paginated & filtered lists =====

    public Task<GitHubListResult<GitHubIssueSummary>> ListIssuesAsync(
        string repository,
        GitHubListQuery? query = null,
        CancellationToken ct = default)
    {
        var effective = query ?? new GitHubListQuery();
        var command = GitHubCommand.ListIssues(repository, effective);
        return ReadListAsync(command, effective, item => ParseIssueSummary(repository, item), ct);
    }

    public Task<GitHubListResult<GitHubPullSummary>> ListPullsAsync(
        string repository,
        GitHubListQuery? query = null,
        CancellationToken ct = default)
    {
        var effective = query ?? new GitHubListQuery();
        var command = GitHubCommand.ListPulls(repository, effective);
        return ReadListAsync(command, effective, item => ParsePullSummary(repository, item), ct);
    }

    // ===== Enhanced detailed views =====

    public Task<GitHubDetailResult<GitHubIssueDetail>> GetIssueAsync(
        string repository,
        int number,
        CancellationToken ct = default)
    {
        var command = GitHubCommand.ViewIssue(repository, number);
        return ReadDetailAsync(command, item => ParseIssueDetail(repository, number, item), ct);
    }

    public Task<GitHubDetailResult<GitHubPullDetail>> GetPullAsync(
        string repository,
        int number,
        CancellationToken ct = default)
    {
        var command = GitHubCommand.ViewPull(repository, number);
        return ReadDetailAsync(command, item => ParsePullDetail(repository, number, item), ct);
    }

    // ===== Controlled light write commands (body via stdin, pre-flight secret scan) =====

    public async Task<GitHubWriteResult> CreateIssueAsync(
        string repository,
        GitHubCreateIssueRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!GitHubCommand.ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        var title = GitHubSecurity.ValidateTitle(request.Title);
        var body = GitHubSecurity.ValidateBody(request.Body, GitHubSecurity.MaxIssueBodyLength, required: false);
        var labels = GitHubSecurity.ValidateLabels(request.Labels);
        if (GitHubSecurity.ContainsSecret(title) || GitHubSecurity.ContainsSecret(body))
            return GitHubWriteResult.Failed(GitHubErrorCodes.SecretDetectedInBody);

        var command = GitHubCommand.CreateIssue(repository, new GitHubCreateIssueRequest(title, body, labels));
        return await ExecuteWriteAsync(command, repository, "issues", expectedNumber: null, isPullCreate: false, ct);
    }

    public Task<GitHubWriteResult> CreateIssueCommentAsync(
        string repository,
        int number,
        GitHubCreateCommentRequest request,
        CancellationToken ct = default) =>
        CreateCommentCoreAsync(repository, "issue", number, request, ct);

    public Task<GitHubWriteResult> CreatePullCommentAsync(
        string repository,
        int number,
        GitHubCreateCommentRequest request,
        CancellationToken ct = default) =>
        CreateCommentCoreAsync(repository, "pr", number, request, ct);

    public async Task<GitHubWriteResult> CreatePullRequestAsync(
        string repository,
        GitHubCreatePullRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!GitHubCommand.ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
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
            return GitHubWriteResult.Failed(GitHubErrorCodes.SecretDetectedInBody);

        var normalized = new GitHubCreatePullRequest(title, request.HeadBranch, request.BaseBranch, body, request.Draft, labels);
        var command = GitHubCommand.CreatePullRequest(repository, normalized);
        return await ExecuteWriteAsync(command, repository, "pull", expectedNumber: null, isPullCreate: true, ct);
    }

    // ===== Internal helpers =====

    private async Task<GitHubWriteResult> CreateCommentCoreAsync(
        string repository,
        string group,
        int number,
        GitHubCreateCommentRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!GitHubCommand.ValidRepository(repository)) throw new ArgumentException("Invalid repository", nameof(repository));
        if (number < 1) throw new ArgumentException("Invalid item number", nameof(number));
        var body = GitHubSecurity.ValidateBody(request.Body, GitHubSecurity.MaxCommentBodyLength, required: true);
        if (GitHubSecurity.ContainsSecret(body))
            return GitHubWriteResult.Failed(GitHubErrorCodes.SecretDetectedInBody);

        var normalized = new GitHubCreateCommentRequest(body);
        var command = group == "pr"
            ? GitHubCommand.CreatePullComment(repository, number, normalized)
            : GitHubCommand.CreateIssueComment(repository, number, normalized);
        var pathSegment = group == "pr" ? "pull" : "issues";
        return await ExecuteWriteAsync(command, repository, pathSegment, expectedNumber: number, isPullCreate: false, ct);
    }

    private async Task<GitHubWriteResult> ExecuteWriteAsync(
        GitHubCommand command,
        string repository,
        string pathSegment,
        int? expectedNumber,
        bool isPullCreate,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var output = await executor.ExecuteAsync(command, _limits, ct);
            if (output.Truncated || Encoding.UTF8.GetByteCount(output.Text) > _limits.MaxBytes)
                return GitHubWriteResult.Failed(GitHubErrorCodes.OutputTruncated);
            if (output.Exit != 0)
            {
                var (errorCode, retryAfter) = ClassifyFailure(output, isPullCreate);
                return GitHubWriteResult.Failed(errorCode, retryAfter);
            }

            if (expectedNumber.HasValue)
            {
                var commentUrl = ExtractSafeCommentUrl(output.Text, repository, pathSegment, expectedNumber.Value);
                return new GitHubWriteResult(true, expectedNumber.Value, commentUrl);
            }

            if (!TryExtractCreatedItem(output.Text, repository, pathSegment, out int createdNumber, out string createdUrl))
                return GitHubWriteResult.Failed(GitHubErrorCodes.CommandFailed);

            return new GitHubWriteResult(true, createdNumber, createdUrl);
        }
        catch (Exception ex) when (IsHandledExecutionException(ex, ct))
        {
            ct.ThrowIfCancellationRequested();
            return GitHubWriteResult.Failed(ClassifyException(ex));
        }
    }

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
                    checks = ParseChecks(item);
            }
            return new GitHubItem(id, Field(item, "title"), Field(item, "state"), url, head, checks);
        }, ct);
    }

    private async Task<GitHubListResult<T>> ReadListAsync<T>(
        GitHubCommand command,
        GitHubListQuery query,
        Func<JsonElement, T> map,
        CancellationToken ct)
    {
        var (skip, fetchLimit) = GitHubCommand.ComputeFetchWindow(query);
        ct.ThrowIfCancellationRequested();
        try
        {
            var output = await executor.ExecuteAsync(command, _limits, ct);
            if (output.Truncated || Encoding.UTF8.GetByteCount(output.Text) > _limits.MaxBytes)
                return GitHubListResult<T>.Unavailable(query.Page, query.PerPage, GitHubErrorCodes.OutputTruncated);
            if (output.Exit != 0)
            {
                var (errorCode, retryAfter) = ClassifyFailure(output, isPullCreate: false);
                return GitHubListResult<T>.Unavailable(query.Page, query.PerPage, errorCode, retryAfter);
            }

            using var json = JsonDocument.Parse(output.Text);
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                return GitHubListResult<T>.Unavailable(query.Page, query.PerPage, GitHubErrorCodes.CommandFailed);

            var all = json.RootElement.EnumerateArray().Select(map).ToList();
            if (query.Sort != GitHubSortField.Default)
                all = ApplySort(all, query.Sort, query.Direction);

            var pageItems = all.Skip(skip).Take(query.PerPage).ToArray();
            bool hasMoreBeyondPage = all.Count > skip + query.PerPage;
            bool hitHardCeiling = skip + query.PerPage >= GitHubCommand.MaxListFetchLimit && all.Count >= GitHubCommand.MaxListFetchLimit;
            bool exactTotalKnown = all.Count != fetchLimit;

            int? total = exactTotalKnown ? all.Count : null;
            int? nextPage = hasMoreBeyondPage && skip + query.PerPage < GitHubCommand.MaxListFetchLimit
                ? query.Page + 1
                : null;
            bool truncated = hitHardCeiling;

            return new GitHubListResult<T>(true, pageItems, query.Page, query.PerPage, total, truncated, nextPage);
        }
        catch (Exception ex) when (IsHandledExecutionException(ex, ct))
        {
            ct.ThrowIfCancellationRequested();
            return GitHubListResult<T>.Unavailable(query.Page, query.PerPage, ClassifyException(ex));
        }
    }

    private async Task<GitHubDetailResult<T>> ReadDetailAsync<T>(
        GitHubCommand command,
        Func<JsonElement, T> map,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var output = await executor.ExecuteAsync(command, _limits, ct);
            if (output.Truncated || Encoding.UTF8.GetByteCount(output.Text) > _limits.MaxBytes)
                return GitHubDetailResult<T>.Unavailable(GitHubErrorCodes.OutputTruncated);
            if (output.Exit != 0)
            {
                var (errorCode, retryAfter) = ClassifyFailure(output, isPullCreate: false);
                return GitHubDetailResult<T>.Unavailable(errorCode, retryAfter);
            }

            using var json = JsonDocument.Parse(output.Text);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return GitHubDetailResult<T>.Unavailable(GitHubErrorCodes.CommandFailed);

            return new GitHubDetailResult<T>(true, map(json.RootElement));
        }
        catch (Exception ex) when (IsHandledExecutionException(ex, ct))
        {
            ct.ThrowIfCancellationRequested();
            return GitHubDetailResult<T>.Unavailable(ClassifyException(ex));
        }
    }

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
        catch (Exception ex) when (IsHandledExecutionException(ex, ct))
        {
            ct.ThrowIfCancellationRequested();
            return GitHubPage<T>.Unavailable;
        }
    }

    private static GitHubIssueSummary ParseIssueSummary(string repository, JsonElement item)
    {
        var (id, url) = ValidateIdentity(repository, "issues", null, item);
        return new GitHubIssueSummary(
            id,
            Field(item, "title"),
            Field(item, "state"),
            url,
            ParseAuthorLogin(item),
            ParseLabels(item),
            ParseAssignees(item),
            ParseMilestone(item),
            ParseCommentsCount(item),
            ParseDateTime(item, "createdAt"),
            ParseDateTime(item, "updatedAt"));
    }

    private static GitHubIssueDetail ParseIssueDetail(string repository, int expectedNumber, JsonElement item)
    {
        var (id, url) = ValidateIdentity(repository, "issues", expectedNumber, item);
        var (body, bodyTruncated) = ParseBody(item, MaxReadBodyBytes);
        var (commentsCount, comments) = ParseComments(item);
        return new GitHubIssueDetail(
            id,
            Field(item, "title"),
            Field(item, "state"),
            url,
            body,
            bodyTruncated,
            ParseAuthorLogin(item),
            ParseLabels(item),
            ParseAssignees(item),
            ParseMilestone(item),
            commentsCount,
            comments,
            ParseDateTime(item, "createdAt"),
            ParseDateTime(item, "updatedAt"));
    }

    private static GitHubPullSummary ParsePullSummary(string repository, JsonElement item)
    {
        var (id, url) = ValidateIdentity(repository, "pull", null, item);
        var headCommit = OptionalRaw(item, "headRefOid");
        if (headCommit != null && !GitRepository.IsCommitId(headCommit)) throw new JsonException();
        return new GitHubPullSummary(
            id,
            Field(item, "title"),
            Field(item, "state"),
            url,
            OptionalBool(item, "isDraft"),
            Optional(item, "headRefName"),
            headCommit,
            Optional(item, "baseRefName"),
            ParseAuthorLogin(item),
            ParseLabels(item),
            ParseAssignees(item),
            ParseMilestone(item),
            ParseCommentsCount(item),
            ParseDateTime(item, "createdAt"),
            ParseDateTime(item, "updatedAt"));
    }

    private static GitHubPullDetail ParsePullDetail(string repository, int expectedNumber, JsonElement item)
    {
        var (id, url) = ValidateIdentity(repository, "pull", expectedNumber, item);
        var headCommit = OptionalRaw(item, "headRefOid");
        if (headCommit != null && !GitRepository.IsCommitId(headCommit)) throw new JsonException();
        var (body, bodyTruncated) = ParseBody(item, MaxReadBodyBytes);
        var (commentsCount, comments) = ParseComments(item);
        var checks = ParseChecks(item);
        var checksSummary = SummarizeChecks(checks);
        var reviews = ParseReviews(item);
        return new GitHubPullDetail(
            id,
            Field(item, "title"),
            Field(item, "state"),
            url,
            body,
            bodyTruncated,
            OptionalBool(item, "isDraft"),
            Optional(item, "mergeable"),
            Optional(item, "headRefName"),
            headCommit,
            Optional(item, "baseRefName"),
            ParseAuthorLogin(item),
            ParseLabels(item),
            ParseAssignees(item),
            ParseMilestone(item),
            commentsCount,
            comments,
            checks,
            checksSummary,
            reviews,
            OptionalInt(item, "changedFiles"),
            OptionalInt(item, "additions"),
            OptionalInt(item, "deletions"),
            ParseDateTime(item, "createdAt"),
            ParseDateTime(item, "updatedAt"));
    }

    private static (int Id, string Url) ValidateIdentity(string repository, string path, int? expectedNumber, JsonElement item)
    {
        int id = item.GetProperty("number").GetInt32();
        var url = $"https://github.com/{repository}/{path}/{id}";
        if (id < 1 || (expectedNumber != null && expectedNumber != id) ||
            !url.Equals(item.GetProperty("url").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new JsonException();
        return (id, url);
    }

    private static GitHubCheck[] ParseChecks(JsonElement item)
    {
        if (!item.TryGetProperty("statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Array)
            return [];
        return rollup.EnumerateArray().Select(check =>
            check.TryGetProperty("context", out _)
                ? new GitHubCheck(Field(check, "context"), Field(check, "state"), null)
                : new GitHubCheck(Field(check, "name"), Field(check, "status"), Optional(check, "conclusion")))
            .ToArray();
    }

    internal static GitHubChecksSummary SummarizeChecks(IReadOnlyList<GitHubCheck> checks)
    {
        if (checks.Count == 0) return new GitHubChecksSummary(0, 0, 0, 0, "none");
        int passed = 0, failed = 0, pending = 0;
        foreach (var check in checks)
        {
            var outcome = (check.Conclusion ?? check.Status).ToUpperInvariant();
            switch (outcome)
            {
                case "FAILURE":
                case "TIMED_OUT":
                case "CANCELLED":
                case "ACTION_REQUIRED":
                case "ERROR":
                case "STARTUP_FAILURE":
                case "STALE":
                    failed++;
                    break;
                case "SUCCESS":
                case "NEUTRAL":
                case "SKIPPED":
                    passed++;
                    break;
                default:
                    pending++;
                    break;
            }
        }
        string overall = failed > 0 ? "failure"
            : pending > 0 ? "pending"
            : passed == checks.Count ? "success"
            : "neutral";
        return new GitHubChecksSummary(checks.Count, passed, failed, pending, overall);
    }

    private static GitHubReview[] ParseReviews(JsonElement item)
    {
        if (!item.TryGetProperty("reviews", out var reviews) || reviews.ValueKind != JsonValueKind.Array)
            return [];
        List<GitHubReview> list = [];
        foreach (var r in reviews.EnumerateArray().Take(50))
        {
            if (r.ValueKind != JsonValueKind.Object) continue;
            var state = Optional(r, "state") ?? "COMMENTED";
            var rawBody = Optional(r, "body");
            string? body = rawBody == null ? null : GitHubSecurity.TruncateUtf8(rawBody, MaxReadCommentBytes).Text;
            list.Add(new GitHubReview(ParseAuthorLogin(r), state, ParseDateTime(r, "submittedAt"), body));
        }
        return [.. list];
    }

    private static GitHubLabel[] ParseLabels(JsonElement item)
    {
        if (!item.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
            return [];
        List<GitHubLabel> list = [];
        foreach (var label in labels.EnumerateArray().Take(50))
        {
            if (label.ValueKind == JsonValueKind.String && label.GetString() is { } text)
            {
                list.Add(new GitHubLabel(Redact(text)));
            }
            else if (label.ValueKind == JsonValueKind.Object && Optional(label, "name") is { } name)
            {
                list.Add(new GitHubLabel(name, Optional(label, "color"), Optional(label, "description")));
            }
        }
        return [.. list];
    }

    private static string[] ParseAssignees(JsonElement item)
    {
        if (!item.TryGetProperty("assignees", out var assignees) || assignees.ValueKind != JsonValueKind.Array)
            return [];
        List<string> list = [];
        foreach (var a in assignees.EnumerateArray().Take(20))
        {
            if (a.ValueKind == JsonValueKind.String && a.GetString() is { } login)
                list.Add(Redact(login));
            else if (a.ValueKind == JsonValueKind.Object && Optional(a, "login") is { } objLogin)
                list.Add(objLogin);
        }
        return [.. list];
    }

    private static string? ParseAuthorLogin(JsonElement item)
    {
        if (!item.TryGetProperty("author", out var author)) return null;
        if (author.ValueKind == JsonValueKind.String) return author.GetString() is { } s ? Redact(s) : null;
        if (author.ValueKind == JsonValueKind.Object) return Optional(author, "login") ?? Optional(author, "name");
        return null;
    }

    private static string? ParseMilestone(JsonElement item)
    {
        if (!item.TryGetProperty("milestone", out var milestone)) return null;
        if (milestone.ValueKind == JsonValueKind.String) return milestone.GetString() is { } s ? Redact(s) : null;
        if (milestone.ValueKind == JsonValueKind.Object) return Optional(milestone, "title");
        return null;
    }

    private static int ParseCommentsCount(JsonElement item)
    {
        if (item.TryGetProperty("commentsCount", out var explicitCount) && explicitCount.ValueKind == JsonValueKind.Number &&
            explicitCount.TryGetInt32(out int count))
            return Math.Max(0, count);
        if (!item.TryGetProperty("comments", out var comments)) return 0;
        return comments.ValueKind switch
        {
            JsonValueKind.Array => comments.GetArrayLength(),
            JsonValueKind.Number when comments.TryGetInt32(out int n) => Math.Max(0, n),
            JsonValueKind.Object when comments.TryGetProperty("totalCount", out var tc) && tc.TryGetInt32(out int t) => Math.Max(0, t),
            _ => 0
        };
    }

    private static (int Count, GitHubComment[] Recent) ParseComments(JsonElement item)
    {
        if (!item.TryGetProperty("comments", out var comments)) return (ParseCommentsCount(item), []);
        if (comments.ValueKind != JsonValueKind.Array) return (ParseCommentsCount(item), []);

        int total = comments.GetArrayLength();
        int skip = Math.Max(0, total - MaxDetailComments);
        List<GitHubComment> recent = [];
        int index = 0;
        foreach (var c in comments.EnumerateArray())
        {
            if (index++ < skip || c.ValueKind != JsonValueKind.Object) continue;
            var (body, truncated) = ParseBody(c, MaxReadCommentBytes);
            recent.Add(new GitHubComment(
                Optional(c, "id"),
                ParseAuthorLogin(c),
                body,
                ParseDateTime(c, "createdAt"),
                OptionalSafeGitHubUrl(c, "url"),
                truncated));
        }
        return (total, [.. recent]);
    }

    private static (string Body, bool Truncated) ParseBody(JsonElement item, int maxBytes)
    {
        var raw = Optional(item, "body") ?? string.Empty;
        return GitHubSecurity.TruncateUtf8(raw, maxBytes);
    }

    private static DateTimeOffset? ParseDateTime(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        return DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt
            : null;
    }

    private static bool OptionalBool(JsonElement item, string name) =>
        item.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static int OptionalInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)
            ? Math.Max(0, v)
            : 0;

    private static string? OptionalSafeGitHubUrl(JsonElement item, string name)
    {
        var url = OptionalRaw(item, name);
        if (url == null) return null;
        return url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) && !GitHubSecurity.ContainsSecret(url)
            ? url
            : null;
    }

    private static List<T> ApplySort<T>(List<T> items, GitHubSortField sort, GitHubSortDirection direction)
    {
        bool asc = direction == GitHubSortDirection.Asc;
        if (typeof(T) == typeof(GitHubIssueSummary))
        {
            var typed = items.Cast<GitHubIssueSummary>();
            IOrderedEnumerable<GitHubIssueSummary> ordered = sort switch
            {
                GitHubSortField.Created => asc
                    ? typed.OrderBy(i => i.CreatedAt ?? DateTimeOffset.MinValue).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.CreatedAt ?? DateTimeOffset.MinValue).ThenByDescending(i => i.Number),
                GitHubSortField.Updated => asc
                    ? typed.OrderBy(i => i.UpdatedAt ?? DateTimeOffset.MinValue).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.UpdatedAt ?? DateTimeOffset.MinValue).ThenByDescending(i => i.Number),
                GitHubSortField.Comments => asc
                    ? typed.OrderBy(i => i.CommentsCount).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.CommentsCount).ThenByDescending(i => i.Number),
                _ => typed.OrderByDescending(i => i.Number)
            };
            return ordered.Cast<T>().ToList();
        }
        if (typeof(T) == typeof(GitHubPullSummary))
        {
            var typed = items.Cast<GitHubPullSummary>();
            IOrderedEnumerable<GitHubPullSummary> ordered = sort switch
            {
                GitHubSortField.Created => asc
                    ? typed.OrderBy(i => i.CreatedAt ?? DateTimeOffset.MinValue).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.CreatedAt ?? DateTimeOffset.MinValue).ThenByDescending(i => i.Number),
                GitHubSortField.Updated => asc
                    ? typed.OrderBy(i => i.UpdatedAt ?? DateTimeOffset.MinValue).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.UpdatedAt ?? DateTimeOffset.MinValue).ThenByDescending(i => i.Number),
                GitHubSortField.Comments => asc
                    ? typed.OrderBy(i => i.CommentsCount).ThenBy(i => i.Number)
                    : typed.OrderByDescending(i => i.CommentsCount).ThenByDescending(i => i.Number),
                _ => typed.OrderByDescending(i => i.Number)
            };
            return ordered.Cast<T>().ToList();
        }
        return items;
    }

    private static GitHubAuthStatus ParseAuthStatus(string rawOutput, string expectedHost)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return new GitHubAuthStatus(true, false, expectedHost, null, [], GitHubErrorCodes.GhNotAuthenticated);

        // Split into per-account blocks when gh reports multiple accounts, preferring Active account: true.
        var lines = rawOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? bestAccount = null;
        string[] bestScopes = [];
        bool bestIsActive = false;

        string? currentAccount = null;
        List<string> currentScopes = [];
        bool currentFailed = false;
        bool currentActive = false;

        void CommitCurrent()
        {
            if (currentAccount == null || currentFailed) return;
            if (bestAccount == null || (currentActive && !bestIsActive))
            {
                bestAccount = currentAccount;
                bestScopes = [.. currentScopes];
                bestIsActive = currentActive;
            }
        }

        foreach (var line in lines)
        {
            if (AuthFailedAccountRegex.IsMatch(line))
            {
                CommitCurrent();
                currentAccount = null;
                currentScopes.Clear();
                currentFailed = true;
                currentActive = false;
                continue;
            }

            var accountMatch = AuthAccountRegex.Match(line);
            if (accountMatch.Success)
            {
                CommitCurrent();
                var matchedHost = accountMatch.Groups["host"].Value;
                var candidateAccount = accountMatch.Groups["account"].Value;
                if (matchedHost.Equals(expectedHost, StringComparison.OrdinalIgnoreCase) &&
                    GitHubSecurity.IsValidLogin(candidateAccount))
                {
                    currentAccount = candidateAccount;
                    currentScopes.Clear();
                    currentFailed = false;
                    currentActive = false;
                }
                else
                {
                    currentAccount = null;
                    currentScopes.Clear();
                    currentFailed = false;
                    currentActive = false;
                }
                continue;
            }

            if (currentAccount == null) continue;

            if (line.Contains("Active account:", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Contains("true", StringComparison.OrdinalIgnoreCase)) currentActive = true;
                else if (line.Contains("false", StringComparison.OrdinalIgnoreCase)) currentActive = false;
            }

            var scopeMatch = TokenScopesRegex.Match(line);
            if (scopeMatch.Success)
            {
                currentScopes.Clear();
                foreach (var rawScope in scopeMatch.Groups["scopes"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var cleaned = rawScope.Trim().Trim('\'', '"');
                    if (GitHubSecurity.IsValidScope(cleaned) && !currentScopes.Contains(cleaned, StringComparer.Ordinal))
                        currentScopes.Add(cleaned);
                }
            }
        }

        CommitCurrent();

        if (bestAccount == null)
            return new GitHubAuthStatus(true, false, expectedHost, null, [], GitHubErrorCodes.GhNotAuthenticated);

        return new GitHubAuthStatus(true, true, expectedHost, bestAccount, bestScopes);
    }

    private static bool TryExtractCreatedItem(string outputText, string repository, string pathSegment,
        out int number, out string url)
    {
        number = 0;
        url = string.Empty;
        string prefix = $"https://github.com/{repository}/{pathSegment}/";
        foreach (var rawLine in outputText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = line[prefix.Length..].TrimEnd('/');
            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0)
            {
                number = id;
                url = prefix + id.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }
        return false;
    }

    private static string? ExtractSafeCommentUrl(string outputText, string repository, string pathSegment, int number)
    {
        string expectedPrefix = $"https://github.com/{repository}/{pathSegment}/{number.ToString(CultureInfo.InvariantCulture)}";
        string altIssuePrefix = $"https://github.com/{repository}/issues/{number.ToString(CultureInfo.InvariantCulture)}";
        foreach (var rawLine in outputText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if ((line.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith(altIssuePrefix, StringComparison.OrdinalIgnoreCase)) &&
                !GitHubSecurity.ContainsSecret(line) &&
                !line.Any(char.IsWhiteSpace))
            {
                return line;
            }
        }
        return null;
    }

    private static string CombineOutput(GitHubOutput output)
    {
        if (string.IsNullOrEmpty(output.ErrorText)) return output.Text;
        if (string.IsNullOrEmpty(output.Text)) return output.ErrorText;
        return output.Text + "\n" + output.ErrorText;
    }

    private static (string ErrorCode, int? RetryAfterSeconds) ClassifyFailure(GitHubOutput output, bool isPullCreate)
    {
        var combined = CombineOutput(output);
        if (combined.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("abuse detection", StringComparison.OrdinalIgnoreCase))
        {
            int? retryAfter = null;
            var m = RetryAfterRegex.Match(combined);
            if (m.Success && int.TryParse(m.Groups["seconds"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sec))
                retryAfter = sec;
            return (GitHubErrorCodes.GhRateLimited, retryAfter);
        }

        if (combined.Contains("not logged into", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("gh auth login", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("bad credentials", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("must be authenticated", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("token has expired", StringComparison.OrdinalIgnoreCase))
        {
            return (GitHubErrorCodes.GhNotAuthenticated, null);
        }

        if (isPullCreate && (
            combined.Contains("head sha can't be blank", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not found on remote", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("could not find branch", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("must first push", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("no commits between", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("head invalid", StringComparison.OrdinalIgnoreCase)))
        {
            return (GitHubErrorCodes.BranchNotPushedToRemote, null);
        }

        if (combined.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("could not resolve to an issue", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("could not resolve to a pullrequest", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return (GitHubErrorCodes.NotFound, null);
        }

        return (GitHubErrorCodes.CommandFailed, null);
    }

    private static string ClassifyException(Exception ex) => ex switch
    {
        GitReadException gre when gre.Code == GitHubErrorCodes.GhUnavailable => GitHubErrorCodes.GhUnavailable,
        GitReadException gre when gre.Code == GitHubErrorCodes.GhTimeout => GitHubErrorCodes.GhTimeout,
        Win32Exception => GitHubErrorCodes.GhUnavailable,
        TimeoutException => GitHubErrorCodes.GhTimeout,
        OperationCanceledException => GitHubErrorCodes.GhTimeout,
        _ => GitHubErrorCodes.CommandFailed
    };

    private static bool IsHandledExecutionException(Exception ex, CancellationToken ct) =>
        ex is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException or TimeoutException or
            Win32Exception || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static string Field(JsonElement item, string name) => Optional(item, name) ?? throw new JsonException();
    private static string? Optional(JsonElement item, string name) =>
        OptionalRaw(item, name) is { } text ? Redact(text) : null;
    private static string? OptionalRaw(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
