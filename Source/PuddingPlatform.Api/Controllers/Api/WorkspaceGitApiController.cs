using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using PuddingGit;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform.Controllers.Api;

[ApiController, Authorize, GitRequest, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
[Route("api/workspaces/{workspaceId}/git")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceGitApiController(WorkspaceGitReader reader) : ControllerBase
{
    private sealed record ResponseBody(bool IsRepository, string RootId, string? WorktreeId, object? Data,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProjectPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorktreePath);
    private sealed record ChangedFile(string Path, string Index, string WorkingTree, string? OriginalPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PhysicalPath);
    private sealed record DiffFile(string Path, string? OriginalPath, string Status, long? Additions, long? Deletions,
        bool Binary, bool TooLarge,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PhysicalPath);
    private sealed record Comparison(string Kind, string? BaseCommit, string? HeadCommit, string[] Files,
        string Patch, bool Truncated, bool Binary, string? FileStatus, string? OriginalPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? PhysicalPaths);

    [HttpGet("capabilities")]
    public Task<IActionResult> Capabilities(string workspaceId, CancellationToken ct) =>
        Access(workspaceId, ct, async (ws, _) =>
        {
            if (!ValidQuery([])) return Invalid();
            if (!MatchesProject(ws)) return Missing();
            var isRepository = await GitRepository.OpenAsync(ws.Project, ct: ct) != null;
            var data = new { canRead = true, canViewPhysicalPath = ws.Physical, ws.CanWrite, ws.CanManage,
                canGitHubRead = true, ws.CanGitHubWrite, isRepository, ws.RootId };
            return Ok(new ResponseBody(isRepository, ws.RootId, null, data, ws.Physical ? ws.Project : null, null));
        });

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
            return new { status.Branch, status.Head, changes, status.Truncated, status.Detached,
                status.Upstream, status.Ahead, status.Behind, status.HasConflicts, status.OperationInProgress };
        });

    [HttpGet("branches")]
    public Task<IActionResult> Branches(string workspaceId, CancellationToken ct) =>
        Read(workspaceId, ct, ["worktreeId"], async (ws, repo, _) =>
        {
            var list = await repo.BranchesAsync(ct);
            var status = await repo.StatusAsync(ct);
            var trees = (await reader.CheckoutsAsync(ws, repo, ct)).Items.ToLookup(t => t.Branch);
            var items = list.Items.Select(b => new
            {
                b.Name, b.Commit, b.Current, isProtected = b.Name is "main" or "master" || b.Current,
                worktreeId = trees[b.Name].FirstOrDefault()?.WorktreeId,
                upstream = b.Current ? status.Upstream : null,
                ahead = b.Current ? status.Ahead : null, behind = b.Current ? status.Behind : null
            });
            return new { items, list.Truncated, list.HasMore };
        });

    [HttpGet("history")]
    public Task<IActionResult> History(string workspaceId, CancellationToken ct, string offset = "0",
        string limit = "30", string? from = null, string? branch = null) =>
        Read(workspaceId, ct, ["worktreeId", "offset", "limit", "from", "branch"], async (ws, repo, _) =>
        {
            if (!int.TryParse(offset, out var skip) || !int.TryParse(limit, out var take) ||
                from != null && branch != null) throw new ArgumentException();
            if (branch != null) from = await repo.ResolveBranchAsync(branch, ct);
            var history = await repo.HistoryAsync(skip, take, from, ct);
            return history with { Items = history.Items.Select(c => c with
                { Subject = ws.Display(c.Subject), Author = ws.Display(c.Author) }).ToArray() };
        });

    [HttpGet("remotes")]
    public Task<IActionResult> Remotes(string workspaceId, CancellationToken ct) =>
        Read(workspaceId, ct, ["worktreeId"], async (ws, repo, _) =>
        {
            var remotes = await repo.RemotesAsync(ct);
            return remotes with { Items = remotes.Items.Select(r => r with { Name = ws.Display(r.Name) }).ToArray() };
        });

    private static string ComparisonKind(string kind) => kind switch
    {
        "working" => "working-tree", "history" => "commit", "compare" => "range", _ => kind
    };

    [HttpGet("diff/files")]
    public Task<IActionResult> DiffFiles(string workspaceId, CancellationToken ct, string kind = "working-tree",
        string? from = null, string? to = null, string offset = "0", string limit = "200") =>
        Read(workspaceId, ct, ["worktreeId", "kind", "from", "to", "offset", "limit"], async (ws, repo, root) =>
        {
            if (!int.TryParse(offset, out var skip) || !int.TryParse(limit, out var take)) throw new ArgumentException();
            var page = await repo.DiffFilesAsync(ComparisonKind(kind), from, to, skip, take, ct);
            var items = page.Items.Where(f => ws.Visible(f.Path) && (f.OriginalPath == null || ws.Visible(f.OriginalPath)))
                .Select(f => new DiffFile(f.Path, f.OriginalPath, f.Status, f.Additions, f.Deletions, f.Binary,
                    f.TooLarge, ws.PhysicalPath(root, f.Path))).ToArray();
            return new { page.BaseCommit, page.HeadCommit, page.TotalFiles, items, page.Truncated, page.HasMore };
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
            return Compare(ws, root, await repo.DiffAsync(ComparisonKind(kind), from, to, path, ct));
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
        if (diff.Files.Any(path => !ws.Visible(path)) || diff.OriginalPath != null && !ws.Visible(diff.OriginalPath)) return null;
        return new(diff.Kind, diff.BaseCommit, diff.HeadCommit, diff.Files, ws.Display(diff.Patch), diff.Truncated,
            diff.Binary, diff.FileStatus, diff.OriginalPath,
            ws.Physical ? diff.Files.Select(path => ws.PhysicalPath(root, path)!).ToArray() : null);
    }

    private bool ValidQuery(string[] allowed) => Request.Query.All(pair =>
        (pair.Key == "rootId" || allowed.Contains(pair.Key)) && pair.Value.Count == 1 &&
        !string.IsNullOrWhiteSpace(pair.Value[0]));

    private bool MatchesProject(GitWorkspace ws) =>
        Request.Query["rootId"].FirstOrDefault() is not { } id || id == ws.RootId;

    private Task<IActionResult> Read(string workspaceId, CancellationToken ct, string[] allowed,
        Func<GitWorkspace, GitRepository, string, Task<object?>> action) =>
        Access(workspaceId, ct, async (ws, _) =>
        {
            if (!ValidQuery(allowed)) return Invalid();
            if (!MatchesProject(ws)) return Missing();
            var repo = await GitRepository.OpenAsync(ws.Project, ct: ct);
            var worktreeId = Request.Query["worktreeId"].FirstOrDefault();
            if (repo == null)
                return Ok(new ResponseBody(false, ws.RootId, null, null, ws.Physical ? ws.Project : null, null));

            var root = ws.Project;
            if (worktreeId != null)
            {
                var tree = await reader.SelectCheckoutAsync(ws, repo, worktreeId, ct);
                if (tree == null) return Missing();
                root = tree.Directory;
                repo = await GitRepository.OpenAsync(ws.Project, root, ct: ct);
                if (repo == null) return Missing();
            }
            var data = await action(ws, repo, root);
            if (data == null) return Missing();
            return Ok(new ResponseBody(true, ws.RootId, worktreeId, data, ws.Physical ? ws.Project : null,
                ws.Physical && worktreeId != null ? root : null));
        });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PathsRequest(string? RootId, string? WorktreeId, string[]? Paths, bool All = false);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CommitRequest(string? RootId, string? WorktreeId, string? Message);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record BranchRequest(string? RootId, string? WorktreeId, string? Name, string? StartPoint, bool Checkout = false);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RemoteRequest(string? RootId, string? WorktreeId, string? Name, string? Url, string? PushUrl);

    [HttpPost("stage"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> Stage(string workspaceId, PathsRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.StageAsync(input.Paths, input.All, stage: true, token));

    [HttpPost("unstage"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> Unstage(string workspaceId, PathsRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.StageAsync(input.Paths, input.All, stage: false, token));

    [HttpPost("commit"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> Commit(string workspaceId, CommitRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.CommitAsync(input.Message, token));

    [HttpPost("branches"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> CreateBranch(string workspaceId, BranchRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.BranchAsync(BranchOperation.Create, input.Name, token, input.StartPoint, input.Checkout));

    [HttpPost("branches/switch"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<IActionResult> SwitchBranch(string workspaceId, BranchRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.BranchAsync(BranchOperation.Switch, input.Name, token));

    [HttpDelete("branches/{**name}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> DeleteBranch(string workspaceId, string name, CancellationToken ct) =>
        Write(workspaceId, Request.Query["rootId"], Request.Query["worktreeId"].FirstOrDefault(), ct,
            (writer, token) => writer.BranchAsync(BranchOperation.Delete,
                name.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase), token));

    [HttpPost("remotes"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> CreateRemote(string workspaceId, RemoteRequest input, CancellationToken ct) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.RemoteAsync(RemoteOperation.Create, input.Name, token, input.Url, input.PushUrl));

    [HttpPatch("remotes"), HttpPut("remotes/{name}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> UpdateRemote(string workspaceId, RemoteRequest input, CancellationToken ct,
        [FromRoute] string? name = null) =>
        Write(workspaceId, input.RootId, input.WorktreeId, ct,
            (writer, token) => writer.RemoteAsync(RemoteOperation.Update, ConsistentName(name, input.Name),
                token, input.Url, input.PushUrl));

    [HttpDelete("remotes"), HttpDelete("remotes/{name}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> DeleteRemote(string workspaceId, CancellationToken ct, [FromRoute] string? name = null,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteRequest? input = null) =>
        Write(workspaceId, input?.RootId ?? Request.Query["rootId"].FirstOrDefault(),
            input?.WorktreeId ?? Request.Query["worktreeId"].FirstOrDefault(), ct,
            (writer, token) => writer.RemoteAsync(RemoteOperation.Delete,
                ConsistentName(name, input?.Name, Request.Query["name"].FirstOrDefault()), token));

    private static string? ConsistentName(params string?[] names)
    {
        var values = names.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return values.Length == 1 ? values[0] : throw new ArgumentException();
    }

    private Task<IActionResult> Write(string workspaceId, string? rootId, string? worktreeId, CancellationToken ct,
        Func<WorkspaceGitWriter, CancellationToken, Task> change) =>
        Access(workspaceId, ct, async (ws, actor) =>
        {
            var minimum = HttpContext.GetEndpoint()?.Metadata.GetMetadata<RequireWorkspaceAccessAttribute>()?.Level;
            var manage = minimum == WorkspaceAccessPolicy.Manage;
            if (minimum is not (WorkspaceAccessPolicy.Write or WorkspaceAccessPolicy.Manage) ||
                !(manage ? ws.CanManage : ws.CanWrite))
                return Failure(manage ? "git_manage_denied" : "git_write_denied");
            if (string.IsNullOrWhiteSpace(rootId) || worktreeId != null && string.IsNullOrWhiteSpace(worktreeId) ||
                (HttpMethods.IsDelete(Request.Method) ? !ValidQuery(["worktreeId", "name"]) : Request.Query.Count != 0) ||
                Request.Query["worktreeId"].FirstOrDefault() is { } selected && selected != worktreeId) return Invalid();
            if (rootId != ws.RootId || !MatchesProject(ws)) return Missing();
            var audit = (GitWriteAudit)HttpContext.Items[typeof(GitWriteAudit)]!;
            var result = await WorkspaceGitWriter.ExecuteAsync(reader, ws, actor, worktreeId, manage, audit, change, ct);
            var status = result.Status;
            var data = new
            {
                status = status == null ? null : new { status.Branch, status.Head, status.Detached, status.HasConflicts,
                    status.OperationInProgress, status.Truncated, dirtyCount = status.Changes.Count(c => ws.Visible(c.Path)) },
                refreshRequired = status == null, commit = result.Commit?.Commit, shortCommit = result.Commit?.ShortCommit,
                branch = result.Commit?.Branch ?? status?.Branch,
                subject = result.Commit == null ? null : ws.Display(result.Commit.Subject)
            };
            return Ok(new ResponseBody(true, ws.RootId, worktreeId, data, null, null));
        });

    private async Task<IActionResult> Access(string workspaceId, CancellationToken ct,
        Func<GitWorkspace, string, Task<IActionResult>> action)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        try
        {
            var ws = await reader.AuthorizeAsync(workspaceId, actor, ct);
            return ws == null ? Failure("workspace_access_denied") : await action(ws, actor);
        }
        catch (ArgumentException) { return Invalid(); }
        catch (GitWriteException ex) { return Failure(ex.Code); }
        catch (GitReadException ex) { return Failure(ex.Code); }
        catch (TimeoutException) { return Failure("git_timeout"); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetRequiredService<ILogger<WorkspaceGitApiController>>()
                .LogWarning("Git request failed: {ExceptionType} {TraceId}", ex.GetType().Name, HttpContext.TraceIdentifier);
            return Failure("git_unavailable");
        }
    }

    private static ObjectResult Invalid() => Failure("invalid_git_argument");
    private static ObjectResult Missing() => Failure("git_resource_not_found");

    internal sealed record GitError(string Code, string Message)
    {
        public object Error => new { Code, Message };
    }

    internal static ObjectResult Failure(string code)
    {
        code = code switch
        {
            "invalid_worktree" or "git_commit_unavailable" or "branch_not_found" or "remote_not_found" => "git_resource_not_found",
            "branch_already_exists" => "branch_exists",
            "conflict" => "worktree_dirty",
            _ => code
        };
        var (status, message) = code switch
        {
            "workspace_access_denied" => (403, "无权访问此仓库，请联系工作区管理员。"),
            "git_write_denied" => (403, "没有修改仓库的权限，请联系工作区管理员。"),
            "git_manage_denied" => (403, "没有管理仓库的权限，请联系工作区管理员。"),
            "git_resource_not_found" => (404, "找不到项目、版本或工作树，请刷新后重试。"),
            "invalid_branch_name" => (400, "分支名称无效，请检查名称和起始分支。"),
            "invalid_remote_url" => (400, "请使用不含密码或令牌的 HTTPS 或 SSH 仓库地址。"),
            "invalid_git_argument" => (400, "参数无效，请检查所选文件、版本或提交信息。"),
            "worktree_dirty" => (409, "工作树有未提交的更改或未完成的操作，请先处理后重试。"),
            "worktree_occupied" => (409, "任务正在使用此工作树，请在任务结束后重试。"),
            "worktree_protected" => (409, "无法确认切换分支不会改动托管目录，请检查目标分支的文件。"),
            "repo_busy_locked" => (409, "仓库正在执行其他操作，请稍后重试。"),
            "branch_exists" => (409, "该分支已存在，请换一个名称。"),
            "branch_protected" => (409, "不能删除当前分支或主分支，请选择其他分支。"),
            "branch_checked_out_in_other_worktree" => (409, "其他工作树正在使用该分支，请先在那里切换分支。"),
            "remote_already_exists" => (409, "同名远程仓库已存在，请换一个名称。"),
            "nothing_staged" => (409, "没有已暂存的更改，请先暂存文件。"),
            "git_write_failed" => (409, "Git 未能完成操作，请刷新并检查仓库状态。"),
            "git_output_limit" => (409, "仓库变更过多，请分批处理后重试。"),
            "git_timeout" => (504, "操作超时，请刷新仓库状态后再试。"),
            _ => (503, "暂时无法访问仓库，请检查项目目录和 Git 配置后重试。")
        };
        return new ObjectResult(new GitError(status == 503 ? "git_unavailable" : code, message)) { StatusCode = status };
    }
}

// Wrap the global workspace filter so that its denials and MVC binding failures are audited as well.
internal sealed class GitRequestAttribute : Attribute, IAsyncResourceFilter, IAlwaysRunResultFilter, IOrderedFilter
{
    public int Order => -3100;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var write = !WorkspaceRouteAuthorizationFilter.ReadMethod(http.Request.Method);
        var audit = new GitWriteAudit();
        if (write) http.Items[typeof(GitWriteAudit)] = audit;
        ResourceExecutedContext? executed = null;
        try
        {
            if (http.User.Identities.Any(i => i.AuthenticationType == ExternalAccessTokenAuthentication.Scheme))
                context.Result = WorkspaceGitApiController.Failure("workspace_access_denied");
            else
                executed = await next();
        }
        finally
        {
            if (write)
            {
                var result = context.Result ?? executed?.Result;
                var code = result switch
                {
                    ObjectResult { Value: WorkspaceGitApiController.GitError error } => error.Code,
                    ObjectResult { StatusCode: 403 } denial => JsonSerializer.SerializeToElement(denial.Value)
                        .TryGetProperty("code", out var reason) ? reason.GetString() : "workspace_access_denied",
                    ObjectResult { StatusCode: 400 } => "invalid_git_argument",
                    OkObjectResult => "ok",
                    _ => http.RequestAborted.IsCancellationRequested ? "cancelled" : "git_write_failed"
                };
                var logger = http.RequestServices.GetRequiredService<ILogger<WorkspaceGitWriter>>();
                logger.LogInformation("Git audit {ActorUserId} {WorkspaceId} {RootId} {WorktreeId} {Action} {TargetSummary} " +
                    "{BeforeRef} {AfterRef} {ResultCode} {TraceId} {OccurredAtUtc}",
                    ChatOwner.Authenticated(http.User), context.RouteData.Values["workspaceId"], audit.RootId,
                    audit.WorktreeId, ((ControllerActionDescriptor)context.ActionDescriptor).ActionName, audit.TargetSummary,
                    audit.BeforeRef, audit.AfterRef, code, http.TraceIdentifier, DateTimeOffset.UtcNow);
            }
        }
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult result || result.Value is WorkspaceGitApiController.GitError) return;
        if (result.StatusCode == 400) context.Result = WorkspaceGitApiController.Failure("invalid_git_argument");
    }

    public void OnResultExecuted(ResultExecutedContext context) { }
}
