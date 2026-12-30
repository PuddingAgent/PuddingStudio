using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Configuration;
using PuddingGit;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using static PuddingGit.GitHubErrorCodes;

namespace PuddingPlatform.Controllers.Api;

[ApiController, Authorize, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
[TypeFilter(typeof(WorkspaceGitHubAccess))]
[Route("api/workspaces/{workspaceId}")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceGitHubApiController(WorkspaceGitReader reader, GitHubReader github,
    TaskGitHubIssues links, PlatformDbContext db, PuddingDataPaths paths, WorkspacePathValidator validator,
    ILogger<WorkspaceGitHubApiController> audit, TimeProvider? clock = null) : ControllerBase
{
    private readonly WorkspaceGitHubRequests _requests = WorkspaceGitHubRequests.For(github, clock);
    private GitHubGrant Grant => HttpContext.Features.Get<GitHubGrant>()!;
    private static readonly string[] Filters =
        ["state", "page", "perPage", "limit", "labels", "assignee", "search", "sort", "direction"];

    [HttpGet("github/status")]
    public async Task<IActionResult> Status(string workspaceId, CancellationToken ct)
    {
        if (!ValidQuery(null)) return Error(InvalidArgument);
        GitWorkspace? ws = null;
        string? origin = null;
        try
        {
            ws = await WorkspaceGitHubAccess.ResolveAsync(db, paths, validator, workspaceId, Grant, ct);
            if (ws == null) return Forbid();
            var git = await GitRepository.OpenAsync(ws.Project, ct: ct);
            if (git != null) origin = await git.GitHubOriginAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // CLI diagnostics still work before the workspace has a local checkout.
        }
        if (Request.Query["rootId"].FirstOrDefault() is { } id && id != ws?.RootId) return NotFound();
        var status = await _requests.ReadAsync(workspaceId, origin ?? "", "status", null, () => github.AuthStatusAsync(), ct);
        // Only report known capabilities. Never expose the CLI transcript, scopes or credential location.
        var permissions = new
        {
            privateRepositories = status.Scopes.Contains("repo"),
            publicRepositories = status.Scopes.Contains("repo") || status.Scopes.Contains("public_repo"),
            workflows = status.Scopes.Contains("workflow")
        };
        return Ok(new
        {
            available = status.Authenticated && origin != null, status.Installed, status.Authenticated,
            status.Host, status.Account, permissions, status.ErrorCode, rootId = ws?.RootId, repository = origin,
            remotes = origin == null ? [] : new[] { new { name = "origin", repository = origin } }
        });
    }

    [HttpGet("github/issues")]
    public Task<IActionResult> Issues(string workspaceId, [FromQuery] GitHubListOptions options, CancellationToken ct) =>
        Remote(workspaceId, ct, (ws, repo) => Page(ws, repo, TaskGitHubIssues.Issue, options,
            q => github.ListIssuesAsync(repo, q), i => i.Number, new GitHubView(ws).Issue, ct), Filters);

    [HttpGet("github/pulls")]
    public Task<IActionResult> Pulls(string workspaceId, [FromQuery] GitHubListOptions options, CancellationToken ct) =>
        Remote(workspaceId, ct, (ws, repo) => Page(ws, repo, TaskGitHubIssues.Pull, options,
            q => github.ListPullsAsync(repo, q), p => p.Number, new GitHubView(ws).Pull, ct), Filters);

    private async Task<IActionResult> Page<T>(GitWorkspace ws, string repo, string kind, GitHubListOptions options,
        Func<GitHubListQuery, Task<GitHubListResult<T>>> fetch, Func<T, int> number,
        Func<T, IEnumerable<string>, object> display, CancellationToken ct)
    {
        if (options.PerPage != null && options.Limit != null) return BadRequest();
        var query = options.Query();
        var page = await _requests.ReadAsync(ws.Id, repo, kind + "-list", query, () => fetch(query), ct);
        if (!page.Available) return ReadError(page.ErrorCode, page.RetryAfterSeconds);
        var ids = await links.TaskIdsAsync(ws, repo, kind, page.Items.Select(number), ct);
        return Ok(new
        {
            page.Available, ws.RootId, repository = repo, page.Page, page.PerPage, page.Total,
            page.Truncated, page.HasMore, page.NextPage,
            items = page.Items.Select(i => display(i, ids[number(i)])).ToArray()
        });
    }

    private Task<GitHubDetailResult<GitHubIssueDetail>> GetIssue(GitWorkspace ws, string repo, int number, CancellationToken ct) =>
        _requests.ReadAsync(ws.Id, repo, "issue", number, () => github.GetIssueAsync(repo, number), ct);

    private Task<GitHubDetailResult<GitHubPullDetail>> GetPull(GitWorkspace ws, string repo, int number, CancellationToken ct) =>
        _requests.ReadAsync(ws.Id, repo, "pull", number, () => github.GetPullAsync(repo, number), ct);

    [HttpGet("github/issues/{number:int:min(1)}")]
    public Task<IActionResult> Issue(string workspaceId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            var result = await GetIssue(ws, repo, number, ct);
            if (result.Item == null) return ReadError(result.ErrorCode, result.RetryAfterSeconds);
            var ids = await links.TaskIdsAsync(ws, repo, TaskGitHubIssues.Issue, [number], ct);
            return Ok(new { available = true, ws.RootId, repository = repo,
                issue = new GitHubView(ws).Issue(result.Item), taskIds = ids[number] });
        });

    [HttpGet("github/pulls/{number:int:min(1)}")]
    public Task<IActionResult> Pull(string workspaceId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            var result = await GetPull(ws, repo, number, ct);
            if (result.Item == null) return ReadError(result.ErrorCode, result.RetryAfterSeconds);
            var ids = await links.TaskIdsAsync(ws, repo, TaskGitHubIssues.Pull, [number], ct);
            return Ok(new { available = true, ws.RootId, repository = repo,
                pull = new GitHubView(ws).Pull(result.Item), taskIds = ids[number] });
        });

    [HttpGet("github/pulls/{number:int:min(1)}/checks")]
    public Task<IActionResult> Checks(string workspaceId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            var result = await GetPull(ws, repo, number, ct);
            if (result.Item == null) return ReadError(result.ErrorCode, result.RetryAfterSeconds);
            var pull = new GitHubView(ws).Pull(result.Item);
            return Ok(new { available = true, ws.RootId, repository = repo,
                items = new[] { new GitHubItem(number, pull.Title, pull.State, pull.Url, pull.HeadCommit, pull.Checks) } });
        });

    [HttpPost("github/issues"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> CreateIssue(string workspaceId, [FromBody] WorkspaceGitHubIssue input, CancellationToken ct) =>
        Publish(workspaceId, TaskGitHubIssues.Issue, null, input, input.RootId, input.Remote, input.LinkTaskId,
            [input.Title, input.Body, .. input.Labels ?? []],
            repo => github.CreateIssueAsync(repo, new(input.Title, input.Body, input.Labels)), ct);

    [HttpPost("github/pulls"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> CreatePull(string workspaceId, [FromBody] WorkspaceGitHubPull input, CancellationToken ct) =>
        !input.Draft ? Task.FromResult(Error(InvalidArgument)) :
        Publish(workspaceId, TaskGitHubIssues.Pull, null, input, input.RootId, input.Remote, input.LinkTaskId,
            [input.Title, input.Body, input.HeadBranch, input.BaseBranch, .. input.Labels ?? []],
            repo => github.CreatePullRequestAsync(repo,
                new(input.Title, input.HeadBranch, input.BaseBranch, input.Body, true, input.Labels)), ct);

    [HttpPost("github/issues/{number:int:min(1)}/comments"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> CommentIssue(string workspaceId, int number, [FromBody] WorkspaceGitHubComment input, CancellationToken ct) =>
        Publish(workspaceId, TaskGitHubIssues.Issue, number, input, input.RootId, input.Remote, null, [input.Body],
            repo => github.CreateIssueCommentAsync(repo, number, new(input.Body)), ct);

    [HttpPost("github/pulls/{number:int:min(1)}/comments"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> CommentPull(string workspaceId, int number, [FromBody] WorkspaceGitHubComment input, CancellationToken ct) =>
        Publish(workspaceId, TaskGitHubIssues.Pull, number, input, input.RootId, input.Remote, null, [input.Body],
            repo => github.CreatePullCommentAsync(repo, number, new(input.Body)), ct);

    private Task<IActionResult> Publish(string workspaceId, string kind, int? number, object input, string? rootId,
        string? remote, string? linkTaskId, string?[] fields, Func<string, Task<GitHubWriteResult>> publish, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            if (rootId != null && rootId != ws.RootId) return NotFound();
            if (remote is not (null or "origin")) return Error(InvalidArgument);
            var digest = WorkspaceGitHubRequests.Digest(new { kind, number, input });
            if (fields.Any(GitHubSecurity.ContainsSecret))
            {
                Audit(digest, SecretDetectedInBody);
                return Error(SecretDetectedInBody);
            }
            var keys = Request.Headers["Idempotency-Key"];
            string? key = keys.FirstOrDefault();
            if (keys.Count > 1 || key != null && (key.Length is 0 or > 128 || key.Any(c => c is < '!' or > '~' or ',')))
                return Error(InvalidArgument);
            if (linkTaskId != null && !await links.OwnsAsync(ws, linkTaskId, ct)) return NotFound();
            var receipt = await _requests.WriteAsync(ws, repo, Grant.Actor, key, digest, () => publish(repo), ct);
            var write = receipt.Result;
            Audit(digest, write.ErrorCode ?? "published");
            if (!write.Succeeded) return Error(write.ErrorCode, write.RetryAfterSeconds);
            bool? linked = linkTaskId == null ? null : write.Number is int n &&
                await receipt.LinkOnceAsync(() => links.LinkAsync(ws, repo, kind, n, linkTaskId, Grant.Actor, CancellationToken.None));
            return Ok(new { write.Succeeded, ws.RootId, repository = repo, write.Number, write.Url, linked });
        });

    private void Audit(string digest, string result) =>
        audit.LogInformation("GitHub write {ActorUserId} {ContentDigest} {ResultCode}", Grant.Actor, digest, result);

    [HttpGet("github/tasks/{taskId}/issues")]
    public Task<IActionResult> Sources(string workspaceId, string taskId, CancellationToken ct) =>
        Sources(workspaceId, taskId, TaskGitHubIssues.Issue, ct);

    [HttpGet("github/tasks/{taskId}/pulls")]
    public Task<IActionResult> PullSources(string workspaceId, string taskId, CancellationToken ct) =>
        Sources(workspaceId, taskId, TaskGitHubIssues.Pull, ct);

    private Task<IActionResult> Sources(string workspaceId, string taskId, string kind, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            if (!await links.OwnsAsync(ws, taskId, ct)) return NotFound();
            var sources = await links.SourcesAsync(ws, repo, kind, taskId, ct);
            return Ok(new { available = true, ws.RootId, repository = repo,
                items = sources.Select(n => Source(repo, kind, n, taskId)) });
        });

    [HttpPut("github/tasks/{taskId}/issues/{number:int:min(1)}")]
    [HttpDelete("github/tasks/{taskId}/issues/{number:int:min(1)}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> Link(string workspaceId, string taskId, int number, CancellationToken ct) =>
        ChangeLink(workspaceId, taskId, TaskGitHubIssues.Issue, number, ct);

    [HttpPut("github/tasks/{taskId}/pulls/{number:int:min(1)}")]
    [HttpDelete("github/tasks/{taskId}/pulls/{number:int:min(1)}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> LinkPull(string workspaceId, string taskId, int number, CancellationToken ct) =>
        ChangeLink(workspaceId, taskId, TaskGitHubIssues.Pull, number, ct);

    private Task<IActionResult> ChangeLink(string workspaceId, string taskId, string kind, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, repo) =>
        {
            if (!await links.OwnsAsync(ws, taskId, ct)) return NotFound();
            bool remove = HttpMethods.IsDelete(Request.Method);
            if (remove)
            {
                // Even a deleted remote item can be unlinked without a gh login.
                await links.UnlinkAsync(ws, repo, kind, number, taskId, ct);
            }
            else
            {
                if (kind == TaskGitHubIssues.Issue)
                {
                    var result = await GetIssue(ws, repo, number, ct);
                    if (result.Item == null) return ReadError(result.ErrorCode, result.RetryAfterSeconds);
                }
                else
                {
                    var result = await GetPull(ws, repo, number, ct);
                    if (result.Item == null) return ReadError(result.ErrorCode, result.RetryAfterSeconds);
                }
                if (!await links.LinkAsync(ws, repo, kind, number, taskId, Grant.Actor, ct)) return NotFound();
            }
            Audit(WorkspaceGitHubRequests.Digest(new { repo, kind, number, taskId }), remove ? "unlinked" : "linked");
            return Ok(new { available = true, ws.RootId, repository = repo, linked = !remove,
                source = Source(repo, kind, number, taskId) });
        });

    private static object Source(string repo, string kind, int number, string taskId) =>
        new { kind = "github-" + kind, taskId, number,
            url = $"https://github.com/{repo}/{(kind == TaskGitHubIssues.Pull ? "pull" : "issues")}/{number}" };

    [HttpGet("github/tasks/{taskId}/deliveries/{deliveryId}/checks")]
    public Task<IActionResult> Delivery(string workspaceId, string taskId, string deliveryId, CancellationToken ct,
        int? pr = null) => Remote(workspaceId, ct, async (ws, origin) =>
        {
            if (pr <= 0) return BadRequest();
            var delivery = (await reader.DeliveriesAsync(ws, taskId, ct, deliveryId)).SingleOrDefault();
            if (delivery == null || !GitRepository.IsCommitId(delivery.HeadCommit)) return NotFound();
            var runs = await github.RunsAsync(origin, delivery.HeadCommit, ct);
            var pull = pr == null ? null : (await github.PullsAsync(origin, pr, ct)).Items.SingleOrDefault();
            return Ok(new { available = runs.Available || pull != null, ws.RootId, repository = origin,
                deliveryId, delivery.HeadCommit, runsAvailable = runs.Available,
                items = runs.Items.Select(run => run with { Name = ws.Display(run.Name), Status = ws.Display(run.Status),
                    Conclusion = run.Conclusion == null ? null : ws.Display(run.Conclusion) }).ToArray(),
                pull = pull == null ? null : Display(ws, pull),
                matchesDelivery = pull?.HeadCommit?.Equals(delivery.HeadCommit, StringComparison.OrdinalIgnoreCase) });
        }, ["pr"]);

    [HttpGet("git/search")]
    public Task<IActionResult> Search(string workspaceId, CancellationToken ct, string? q = null) =>
        Read(workspaceId, ct, async (ws, git, origin) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length > 128 || q.Any(char.IsControl) || GitHubReader.Redact(q) != q)
                return BadRequest();
            return Ok(await WorkspaceRepositorySearch.SearchAsync(ws, git, github, origin, q.Trim(), ct));
        }, ["q"], search: true);

    private static GitHubItem Display(GitWorkspace ws, GitHubItem item) => item with
    {
        Title = ws.Display(item.Title), State = ws.Display(item.State),
        Checks = item.Checks?.Select(check => check with { Name = ws.Display(check.Name),
            Status = ws.Display(check.Status), Conclusion = check.Conclusion == null ? null : ws.Display(check.Conclusion) })
            .ToArray()
    };

    private IActionResult Error(string? code, int? retryAfterSeconds = null)
    {
        var status = code switch
        {
            InvalidArgument or SecretDetectedInBody => 400,
            GitHubErrorCodes.NotFound => 404,
            BranchNotPushedToRemote or WorkspaceGitHubRequests.KeyConflict => 409,
            GhRateLimited => 429,
            GhTimeout => 504,
            GhUnavailable or GhNotAuthenticated => 503,
            _ => 502
        };
        if (status == 429)
        {
            retryAfterSeconds = Math.Max(1, retryAfterSeconds ?? 60);
            Response.Headers.RetryAfter = retryAfterSeconds.ToString();
        }
        return StatusCode(status, new { available = false, code, retryAfterSeconds });
    }

    private IActionResult ReadError(string? code, int? retry = null) =>
        code is GhRateLimited or GitHubErrorCodes.NotFound or GhTimeout ? Error(code, retry) : Unavailable(code);

    private IActionResult Unavailable(string? code = null) =>
        Ok(new { available = false, code, items = Array.Empty<object>() });

    private Task<IActionResult> Remote(string workspaceId, CancellationToken ct,
        Func<GitWorkspace, string, Task<IActionResult>> action, string[]? parameters = null) =>
        Read(workspaceId, ct, (ws, _, origin) => origin == null
            ? Task.FromResult(HttpMethods.IsPost(Request.Method) ? Error(GhUnavailable) : Unavailable())
            : action(ws, origin), parameters);

    private bool ValidQuery(string[]? parameters)
    {
        foreach (var (name, values) in Request.Query)
        {
            if ((name != "rootId" && name != "remote" && parameters?.Contains(name) != true) ||
                (values.Count != 1 && name != "labels") || values.Any(string.IsNullOrWhiteSpace))
                return false;
        }
        return Request.Query["remote"].FirstOrDefault() is null or "origin";
    }

    private async Task<IActionResult> Read(string workspaceId, CancellationToken ct,
        Func<GitWorkspace, GitRepository, string?, Task<IActionResult>> action, string[]? parameters = null,
        bool search = false)
    {
        try
        {
            var ws = search ? await reader.AuthorizeAsync(workspaceId, Grant.Actor, ct)
                : await WorkspaceGitHubAccess.ResolveAsync(db, paths, validator, workspaceId, Grant, ct);
            if (ws == null) return Forbid();
            if (!ValidQuery(parameters)) return Error(InvalidArgument);
            if (Request.Query["rootId"].FirstOrDefault() is { } id && id != ws.RootId) return NotFound();
            var git = await GitRepository.OpenAsync(ws.Project, ct: ct);
            if (git == null)
                return HttpMethods.IsPost(Request.Method) ? Error(GhUnavailable) : Unavailable();
            return await action(ws, git, await git.GitHubOriginAsync(ct));
        }
        catch (ArgumentException) { return Error(InvalidArgument); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
        {
            return HttpMethods.IsPost(Request.Method) ? Error(GhUnavailable) : Unavailable();
        }
    }
}
