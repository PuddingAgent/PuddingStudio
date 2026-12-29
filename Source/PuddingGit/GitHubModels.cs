namespace PuddingGit;

public static class GitHubErrorCodes
{
    public const string GhUnavailable = "gh_unavailable";
    public const string GhNotAuthenticated = "gh_not_authenticated";
    public const string GhTimeout = "gh_timeout";
    public const string GhRateLimited = "github_rate_limited";
    public const string SecretDetectedInBody = "secret_detected_in_body";
    public const string BranchNotPushedToRemote = "branch_not_pushed_to_remote";
    public const string InvalidArgument = "invalid_github_argument";
    public const string NotFound = "github_resource_not_found";
    public const string OutputTruncated = "gh_output_truncated";
    public const string CommandFailed = "gh_command_failed";
}

public sealed record GitHubAuthStatus(
    bool Installed,
    bool Authenticated,
    string Host,
    string? Account,
    IReadOnlyList<string> Scopes,
    string? ErrorCode = null)
{
    internal GitHubExecutable? Executable { get; init; }
    public string? GhPath => Executable?.FileName;
    public string? GhSource => Executable?.Source;
}

public enum GitHubItemStateFilter
{
    Open,
    Closed,
    Merged,
    All
}

public enum GitHubSortField
{
    Default,
    Created,
    Updated,
    Comments
}

public enum GitHubSortDirection
{
    Desc,
    Asc
}

public sealed record GitHubListQuery(
    GitHubItemStateFilter State = GitHubItemStateFilter.Open,
    IReadOnlyList<string>? Labels = null,
    string? Assignee = null,
    string? Search = null,
    int Page = 1,
    int PerPage = 30,
    GitHubSortField Sort = GitHubSortField.Default,
    GitHubSortDirection Direction = GitHubSortDirection.Desc);

public sealed record GitHubListResult<T>(
    bool Available,
    IReadOnlyList<T> Items,
    int Page,
    int PerPage,
    int? Total,
    bool Truncated,
    int? NextPage,
    string? ErrorCode = null,
    int? RetryAfterSeconds = null)
{
    public bool HasMore => NextPage.HasValue || Truncated;

    public static GitHubListResult<T> Unavailable(int page, int perPage, string errorCode, int? retryAfterSeconds = null) =>
        new(false, [], page, perPage, null, false, null, errorCode, retryAfterSeconds);
}

public sealed record GitHubDetailResult<T>(
    bool Available,
    T? Item,
    string? ErrorCode = null,
    int? RetryAfterSeconds = null)
{
    public static GitHubDetailResult<T> Unavailable(string errorCode, int? retryAfterSeconds = null) =>
        new(false, default, errorCode, retryAfterSeconds);
}

public sealed record GitHubLabel(string Name, string? Color = null, string? Description = null);

public sealed record GitHubComment(
    string? Id,
    string? Author,
    string Body,
    DateTimeOffset? CreatedAt,
    string? Url = null,
    bool BodyTruncated = false);

public sealed record GitHubReview(
    string? Author,
    string State,
    DateTimeOffset? SubmittedAt,
    string? Body = null);

public sealed record GitHubChecksSummary(
    int Total,
    int Passed,
    int Failed,
    int Pending,
    string OverallStatus);

public sealed record GitHubIssueSummary(
    int Number,
    string Title,
    string State,
    string Url,
    string? Author,
    IReadOnlyList<GitHubLabel> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    int CommentsCount,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record GitHubIssueDetail(
    int Number,
    string Title,
    string State,
    string Url,
    string Body,
    bool BodyTruncated,
    string? Author,
    IReadOnlyList<GitHubLabel> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    int CommentsCount,
    IReadOnlyList<GitHubComment> Comments,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record GitHubPullSummary(
    int Number,
    string Title,
    string State,
    string Url,
    bool IsDraft,
    string? HeadRefName,
    string? HeadCommit,
    string? BaseRefName,
    string? Author,
    IReadOnlyList<GitHubLabel> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    int CommentsCount,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record GitHubPullDetail(
    int Number,
    string Title,
    string State,
    string Url,
    string Body,
    bool BodyTruncated,
    bool IsDraft,
    string? Mergeable,
    string? HeadRefName,
    string? HeadCommit,
    string? BaseRefName,
    string? Author,
    IReadOnlyList<GitHubLabel> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    int CommentsCount,
    IReadOnlyList<GitHubComment> Comments,
    IReadOnlyList<GitHubCheck> Checks,
    GitHubChecksSummary ChecksSummary,
    IReadOnlyList<GitHubReview> Reviews,
    int ChangedFilesCount,
    int Additions,
    int Deletions,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record GitHubCreateIssueRequest(
    string Title,
    string? Body = null,
    IReadOnlyList<string>? Labels = null);

public sealed record GitHubCreateCommentRequest(string Body);

public sealed record GitHubCreatePullRequest(
    string Title,
    string HeadBranch,
    string BaseBranch,
    string? Body = null,
    bool Draft = true,
    IReadOnlyList<string>? Labels = null);

public sealed record GitHubWriteResult(
    bool Succeeded,
    int? Number,
    string? Url,
    string? ErrorCode = null,
    int? RetryAfterSeconds = null)
{
    public static GitHubWriteResult Failed(string errorCode, int? retryAfterSeconds = null) =>
        new(false, null, null, errorCode, retryAfterSeconds);
}
