using PuddingGit;

namespace PuddingPlatform.Services;

public sealed record GitHubListOptions(GitHubItemStateFilter State = GitHubItemStateFilter.Open,
    string[]? Labels = null, string? Assignee = null, string? Search = null, int Page = 1,
    int? PerPage = null, int? Limit = null, GitHubSortField Sort = GitHubSortField.Default,
    GitHubSortDirection Direction = GitHubSortDirection.Desc)
{
    internal GitHubListQuery Query() => new(State, Labels, Assignee, Search, Page,
        PerPage ?? Limit ?? 30, Sort, Direction);
}

public sealed record WorkspaceGitHubIssue(string Title, string? Body = null, string[]? Labels = null,
    string? RootId = null, string? Remote = null, string? LinkTaskId = null);

public sealed record WorkspaceGitHubPull(string Title, string HeadBranch, string BaseBranch, string? Body = null,
    bool Draft = true, string[]? Labels = null, string? RootId = null, string? Remote = null, string? LinkTaskId = null);

public sealed record WorkspaceGitHubComment(string Body, string? RootId = null, string? Remote = null);

/// <summary>Project cached adapter data after applying this request's physical-path permission.</summary>
internal sealed class GitHubView(GitWorkspace ws)
{
    private string? Text(string? value) => value == null ? null : ws.Display(value);
    private GitHubLabel Label(GitHubLabel l) => new(ws.Display(l.Name), Text(l.Color), Text(l.Description));
    private GitHubComment Comment(GitHubComment c) => c with
    {
        Id = Text(c.Id), Author = Text(c.Author), Body = ws.Display(c.Body), Url = Text(c.Url)
    };

    internal object Issue(GitHubIssueSummary i, IEnumerable<string> linkedTaskIds) => new
    {
        i.Number, title = ws.Display(i.Title), state = ws.Display(i.State), i.Url, author = Text(i.Author),
        labels = i.Labels.Select(Label).ToArray(), assignees = i.Assignees.Select(ws.Display).ToArray(),
        milestone = Text(i.Milestone), i.CommentsCount, i.CreatedAt, i.UpdatedAt, linkedTaskIds
    };

    internal object Pull(GitHubPullSummary p, IEnumerable<string> linkedTaskIds) => new
    {
        p.Number, title = ws.Display(p.Title), state = ws.Display(p.State), p.Url, author = Text(p.Author),
        labels = p.Labels.Select(Label).ToArray(), assignees = p.Assignees.Select(ws.Display).ToArray(),
        milestone = Text(p.Milestone), p.CommentsCount, p.CreatedAt, p.UpdatedAt, linkedTaskIds,
        p.IsDraft, headRefName = Text(p.HeadRefName), baseRefName = Text(p.BaseRefName), p.HeadCommit
    };

    internal GitHubIssueDetail Issue(GitHubIssueDetail i) => i with
    {
        Title = ws.Display(i.Title), State = ws.Display(i.State), Author = Text(i.Author),
        Labels = i.Labels.Select(Label).ToArray(), Assignees = i.Assignees.Select(ws.Display).ToArray(),
        Milestone = Text(i.Milestone), Body = ws.Display(i.Body), Comments = i.Comments.Select(Comment).ToArray()
    };

    internal GitHubPullDetail Pull(GitHubPullDetail p) => p with
    {
        Title = ws.Display(p.Title), State = ws.Display(p.State), Author = Text(p.Author),
        Labels = p.Labels.Select(Label).ToArray(), Assignees = p.Assignees.Select(ws.Display).ToArray(),
        Milestone = Text(p.Milestone), Body = ws.Display(p.Body), Comments = p.Comments.Select(Comment).ToArray(),
        HeadRefName = Text(p.HeadRefName), BaseRefName = Text(p.BaseRefName), Mergeable = Text(p.Mergeable),
        Checks = p.Checks.Select(c => new GitHubCheck(ws.Display(c.Name), ws.Display(c.Status), Text(c.Conclusion))).ToArray(),
        Reviews = p.Reviews.Select(r => r with
            { Author = Text(r.Author), State = ws.Display(r.State), Body = Text(r.Body) }).ToArray()
    };
}
