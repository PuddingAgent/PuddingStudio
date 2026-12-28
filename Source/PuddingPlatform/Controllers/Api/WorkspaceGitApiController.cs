using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingGit;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform.Controllers.Api;

[ApiController, Authorize, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
[Route("api/workspaces/{workspaceId}/git")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceGitApiController(WorkspaceGitReader reader) : ControllerBase
{
    private sealed record ResponseBody(bool IsRepository, string RootId, string? WorktreeId, object? Data,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProjectPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorktreePath);
    private sealed record ChangedFile(string Path, string Index, string WorkingTree, string? OriginalPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PhysicalPath);
    private sealed record Comparison(string Kind, string? BaseCommit, string? HeadCommit, string[] Files,
        string Patch, bool Truncated,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? PhysicalPaths);

    [HttpGet("worktrees")]
    public Task<IActionResult> Worktrees(string workspaceId, CancellationToken ct) =>
        Read(workspaceId, ct, [], async (ws, repo, _) => await reader.CheckoutsAsync(ws, repo, ct));

    [HttpGet("status")]
    public Task<IActionResult> Status(string workspaceId, CancellationToken ct) =>
        Read(workspaceId, ct, ["worktreeId"], async (ws, repo, root) =>
        {
            var status = await repo.StatusAsync(ct);
            var changes = status.Changes.Where(c => ws.Visible(c.Path) && (c.OriginalPath == null || ws.Visible(c.OriginalPath)))
                .Select(c => new ChangedFile(c.Path, c.Index, c.WorkingTree, c.OriginalPath, ws.PhysicalPath(root, c.Path)));
            return new { status.Branch, status.Head, changes, status.Truncated };
        });

    [HttpGet("branches")]
    public Task<IActionResult> Branches(string workspaceId, CancellationToken ct) =>
        Read(workspaceId, ct, ["worktreeId"], async (_, repo, _) => await repo.BranchesAsync(ct));

    [HttpGet("history")]
    public Task<IActionResult> History(string workspaceId, CancellationToken ct, string offset = "0",
        string limit = "30", string? from = null) =>
        Read(workspaceId, ct, ["worktreeId", "offset", "limit", "from"], async (ws, repo, _) =>
        {
            if (!int.TryParse(offset, out var skip) || !int.TryParse(limit, out var take)) throw new ArgumentException();
            var history = await repo.HistoryAsync(skip, take, from, ct);
            return history with { Items = history.Items.Select(c => c with
                { Subject = ws.Display(c.Subject), Author = ws.Display(c.Author) }).ToArray() };
        });

    [HttpGet("diff")]
    public Task<IActionResult> Diff(string workspaceId, CancellationToken ct, string kind = "working-tree",
        string? from = null, string? to = null, string? path = null) =>
        Read(workspaceId, ct, ["worktreeId", "kind", "from", "to", "path"], async (ws, repo, root) =>
        {
            if (path != null && !ws.Visible(path)) throw new ArgumentException();
            if (kind == "untracked")
            {
                if (path == null || from != null || to != null) throw new ArgumentException();
                var diff = await WorkspaceGitReader.UntrackedAsync(repo, root, path, ct);
                return diff == null ? null : Compare(ws, root, diff);
            }
            return Compare(ws, root, await repo.DiffAsync(kind, from, to, path, ct));
        });

    [HttpGet("tasks/{taskId}/deliveries")]
    public Task<IActionResult> Deliveries(string workspaceId, string taskId, CancellationToken ct) =>
        Read(workspaceId, ct, [], async (ws, _, _) => await reader.DeliveriesAsync(ws, taskId, ct));

    [HttpGet("tasks/{taskId}/deliveries/{deliveryId}/diff")]
    public Task<IActionResult> DeliveryDiff(string workspaceId, string taskId, string deliveryId,
        CancellationToken ct, string? previousDeliveryId = null) =>
        Read(workspaceId, ct, ["previousDeliveryId"], async (ws, repo, root) =>
        {
            var diff = await reader.FrozenAsync(ws, taskId, deliveryId, previousDeliveryId, repo, ct);
            return diff == null ? null : Compare(ws, root, diff);
        });

    private static Comparison? Compare(GitWorkspace ws, string root, GitDiff diff)
    {
        // A unified patch is indivisible. Do not expose restricted entries via a multi-file request.
        if (diff.Files.Any(path => !ws.Visible(path))) return null;
        return new(diff.Kind, diff.BaseCommit, diff.HeadCommit, diff.Files, ws.Display(diff.Patch), diff.Truncated,
            ws.Physical ? diff.Files.Select(path => ws.PhysicalPath(root, path)!).ToArray() : null);
    }

    private async Task<IActionResult> Read(string workspaceId, CancellationToken ct, string[] allowed,
        Func<GitWorkspace, GitRepository, string, Task<object?>> action)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        if (User.Identity?.AuthenticationType == ExternalAccessTokenAuthentication.Scheme) return Forbid();
        try
        {
            var ws = await reader.AuthorizeAsync(workspaceId, actor, ct);
            if (ws == null) return Forbid();
            foreach (var (name, values) in Request.Query)
                if ((name != "rootId" && !allowed.Contains(name)) || values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
                    return Invalid();
            if (Request.Query["rootId"].FirstOrDefault() is { } id && id != ws.RootId) return Missing();
            var project = await GitRepository.OpenAsync(ws.Project, ct: ct);
            var worktreeId = Request.Query["worktreeId"].FirstOrDefault();
            if (project == null)
                return Ok(new ResponseBody(false, ws.RootId, null, null, ws.Physical ? ws.Project : null, null));

            var repo = project;
            string root = ws.Project;
            if (worktreeId != null)
            {
                var matches = (await reader.CheckoutsAsync(ws, project, ct)).Items
                    .Where(t => t.WorktreeId == worktreeId).ToArray();
                if (matches.Length != 1) return Missing();
                root = matches[0].Directory;
                repo = await GitRepository.OpenAsync(ws.Project, root, ct: ct);
                if (repo == null) return Missing();
            }
            var data = await action(ws, repo, root);
            if (data == null) return Missing();
            return Ok(new ResponseBody(true, ws.RootId, worktreeId, data, ws.Physical ? ws.Project : null,
                ws.Physical && worktreeId != null ? root : null));
        }
        catch (ArgumentException) { return Invalid(); }
        catch (GitReadException ex) when (ex.Code == "git_timeout")
        {
            return StatusCode(504, new { message = "读取仓库超时，请缩小比较范围后重试。" });
        }
        catch (GitReadException ex) when (ex.Code == "git_commit_unavailable") { return Missing(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or RegexMatchTimeoutException)
        {
            return StatusCode(503, new { message = "暂时无法读取仓库，请检查项目目录和 Git 安装后重试。" });
        }
    }

    private BadRequestObjectResult Invalid() => BadRequest(new { message = "比较参数无效，请重新选择版本或文件。" });
    private NotFoundObjectResult Missing() => NotFound(new { message = "找不到可查看的版本或工作树，请刷新后重试。" });
}
