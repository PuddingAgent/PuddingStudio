using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingGit;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Security;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

[ApiController, Authorize, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
[Route("api/workspaces/{workspaceId}")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceGitHubApiController(WorkspaceGitReader reader, GitHubReader github,
    TaskGitHubIssues links) : ControllerBase
{
    [HttpGet("github/issues")]
    public Task<IActionResult> Issues(string workspaceId, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) => Page(ws, origin, await github.IssuesAsync(origin, ct: ct)));

    [HttpGet("github/pulls")]
    public Task<IActionResult> Pulls(string workspaceId, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) => Page(ws, origin, await github.PullsAsync(origin, ct: ct)));

    [HttpGet("github/pulls/{number:int:min(1)}/checks")]
    public Task<IActionResult> Checks(string workspaceId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) => Page(ws, origin, await github.PullsAsync(origin, number, ct)));

    [HttpGet("github/issues/{number:int:min(1)}")]
    public Task<IActionResult> Issue(string workspaceId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) =>
        {
            var page = await github.IssuesAsync(origin, number, ct);
            if (!page.Available) return Unavailable();
            return Ok(new { available = true, ws.RootId, repository = origin, issue = Display(ws, page.Items.Single()),
                taskIds = await links.TaskIdsAsync(ws, origin, number, ct) });
        });

    [HttpGet("github/tasks/{taskId}/issues")]
    public Task<IActionResult> Sources(string workspaceId, string taskId, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) =>
        {
            if (!await links.OwnsAsync(ws, taskId, ct)) return NotFound();
            var sources = await links.SourcesAsync(ws, origin, taskId, ct);
            return Ok(new { available = true, ws.RootId, repository = origin,
                items = sources.Select(number => Source(origin, number, taskId)) });
        });

    // Only the local reference is written. The issue must exist in the selected project.
    [HttpPut("github/tasks/{taskId}/issues/{number:int:min(1)}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> Link(string workspaceId, string taskId, int number, CancellationToken ct) =>
        Remote(workspaceId, ct, async (ws, origin) =>
        {
            if (!await links.OwnsAsync(ws, taskId, ct)) return NotFound();
            var issue = await github.IssuesAsync(origin, number, ct);
            if (!issue.Available) return Unavailable();
            if (!await links.LinkAsync(ws, origin, number, taskId, ChatOwner.Authenticated(User)!, ct))
                return NotFound();
            return Ok(new { available = true, ws.RootId, repository = origin, source = Source(origin, number, taskId) });
        });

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
        }, "pr");

    [HttpGet("git/search")]
    public Task<IActionResult> Search(string workspaceId, CancellationToken ct, string? q = null) =>
        Read(workspaceId, ct, async (ws, git, origin) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length > 128 || q.Any(char.IsControl) || GitHubReader.Redact(q) != q)
                return BadRequest();
            return Ok(await WorkspaceRepositorySearch.SearchAsync(ws, git, github, origin, q.Trim(), ct));
        }, "q");

    private static object Source(string origin, int number, string taskId) =>
        new { kind = "github-issue", taskId, number, url = $"https://github.com/{origin}/issues/{number}" };

    private static GitHubItem Display(GitWorkspace ws, GitHubItem item) => item with
    {
        Title = ws.Display(item.Title), State = ws.Display(item.State),
        Checks = item.Checks?.Select(check => check with { Name = ws.Display(check.Name),
            Status = ws.Display(check.Status), Conclusion = check.Conclusion == null ? null : ws.Display(check.Conclusion) })
            .ToArray()
    };

    private IActionResult Page(GitWorkspace ws, string origin, GitHubPage<GitHubItem> page) =>
        Ok(new { page.Available, ws.RootId, repository = origin, items = page.Items.Select(i => Display(ws, i)).ToArray() });

    private IActionResult Unavailable() => Ok(new { available = false, items = Array.Empty<object>() });

    private Task<IActionResult> Remote(string workspaceId, CancellationToken ct,
        Func<GitWorkspace, string, Task<IActionResult>> action, string? parameter = null) =>
        Read(workspaceId, ct, (ws, _, origin) => origin == null
            ? Task.FromResult(Unavailable()) : action(ws, origin), parameter);

    private async Task<IActionResult> Read(string workspaceId, CancellationToken ct,
        Func<GitWorkspace, GitRepository, string?, Task<IActionResult>> action, string? parameter)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        if (User.Identity?.AuthenticationType == ExternalAccessTokenAuthentication.Scheme) return Forbid();
        try
        {
            var ws = await reader.AuthorizeAsync(workspaceId, actor, ct);
            if (ws == null) return Forbid();
            foreach (var (name, values) in Request.Query)
                if ((name != "rootId" && name != parameter) || values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
                    return BadRequest();
            if (Request.Query["rootId"].FirstOrDefault() is { } id && id != ws.RootId) return NotFound();
            var git = await GitRepository.OpenAsync(ws.Project, ct: ct);
            if (git == null) return Unavailable();
            return await action(ws, git, await git.GitHubOriginAsync(ct));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
        {
            return Unavailable();
        }
    }
}
