using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.Extensions.DependencyInjection;
using PuddingGit;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Matches GET /worktrees only when a `scope` query parameter is present, preserving backward
/// compatibility with WorkspaceGitApiController.Worktrees without route ambiguity.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WorktreeScopeQueryConstraintAttribute : Attribute, IActionConstraint
{
    public int Order => 0;

    public bool Accept(ActionConstraintContext context) =>
        context.RouteContext.HttpContext.Request.Query.ContainsKey("scope");
}

[ApiController, Authorize, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
[Route("api/workspaces/{workspaceId}/git/worktrees")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceGitWorktreesApiController(IServiceProvider services) : ControllerBase
{
    private sealed record ResponseBody(
        bool IsRepository,
        string RootId,
        string? WorktreeId,
        object? Data,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProjectPath,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorktreePath);

    private WorkspaceGitWorktreeService ResolveService() =>
        services.GetService<WorkspaceGitWorktreeService>()
        ?? ActivatorUtilities.CreateInstance<WorkspaceGitWorktreeService>(services);

    [HttpGet]
    [WorktreeScopeQueryConstraint]
    public Task<IActionResult> List(
        string workspaceId,
        CancellationToken ct,
        string scope = "all",
        string? includeBuildOutputs = null,
        string? idleDays = null,
        string? summary = null) =>
        ExecuteAsync(
            workspaceId,
            WorkspaceAccessPolicy.ReadOnly,
            requireManage: false,
            allowedQueryKeys: ["scope", "includeBuildOutputs", "idleDays", "summary"],
            ct,
            async (service, ws, actor) =>
            {
                bool allowCaches = ParseOptionalBool(includeBuildOutputs, "includeBuildOutputs");
                int days = ParseOptionalInt(idleDays, "idleDays");
                var quick = ParseOptionalBool(summary, "summary");
                var result = await service.ListAsync(ws, actor, scope, quick, allowCaches, days, ct);
                return Ok(new ResponseBody(result != null, ws.RootId, null, result, ws.Physical ? ws.Project : null, null));
            });

    [HttpPost]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> Create(
        string workspaceId,
        [FromBody] WorktreeCreateRequest request,
        CancellationToken ct) =>
        ExecuteManageAsync(
            workspaceId,
            allowedQueryKeys: [],
            ct,
            async (service, ws, repo, actor) =>
            {
                var item = await service.CreateAsync(ws, repo, actor, HttpContext.TraceIdentifier, request, ct);
                return Ok(new ResponseBody(true, ws.RootId, item.WorktreeId, item,
                    ws.Physical ? ws.Project : null, item.WorktreePath));
            });

    [HttpPost("reclaim/preview")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> PreviewReclaim(
        string workspaceId,
        [FromBody] WorktreeReclaimPreviewRequest request,
        CancellationToken ct) =>
        ExecuteManageAsync(
            workspaceId,
            allowedQueryKeys: [],
            ct,
            async (service, ws, repo, actor) =>
            {
                var preview = await service.PreviewReclaimAsync(ws, repo, actor, request, ct);
                return Ok(new ResponseBody(true, ws.RootId, null, preview, ws.Physical ? ws.Project : null, null));
            });

    [HttpPost("{worktreeId}/release")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> Release(
        string workspaceId,
        string worktreeId,
        [FromBody] WorktreeReleaseRequest request,
        CancellationToken ct) =>
        ExecuteManageAsync(
            workspaceId,
            allowedQueryKeys: [],
            ct,
            async (service, ws, repo, actor) =>
            {
                var item = await service.ReleaseLifecycleAsync(
                    ws, repo, actor, HttpContext.TraceIdentifier, worktreeId, request, ct);
                return Ok(new ResponseBody(true, ws.RootId, item.WorktreeId, item,
                    ws.Physical ? ws.Project : null, item.WorktreePath));
            });

    [HttpDelete("{worktreeId}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public Task<IActionResult> Delete(
        string workspaceId,
        string worktreeId,
        CancellationToken ct,
        string? rootId = null,
        string? confirmToken = null,
        string? includeBuildOutputs = null) =>
        ExecuteManageAsync(
            workspaceId,
            allowedQueryKeys: ["confirmToken", "includeBuildOutputs"],
            ct,
            async (service, ws, repo, actor) =>
            {
                bool allowCaches = ParseOptionalBool(includeBuildOutputs, "includeBuildOutputs");
                var result = await service.RemoveAsync(
                    ws, repo, actor, HttpContext.TraceIdentifier, worktreeId, rootId, confirmToken, allowCaches, ct);
                return Ok(new ResponseBody(true, ws.RootId, worktreeId, result, ws.Physical ? ws.Project : null, null));
            });

    private Task<IActionResult> ExecuteManageAsync(
        string workspaceId,
        string[] allowedQueryKeys,
        CancellationToken ct,
        Func<WorkspaceGitWorktreeService, GitWorkspace, GitRepository, string, Task<IActionResult>> action) =>
        ExecuteAsync(workspaceId, WorkspaceAccessPolicy.Manage, requireManage: true, allowedQueryKeys, ct,
            async (service, ws, actor) =>
            {
                var project = await GitRepository.OpenAsync(ws.Project, ct: ct);
                if (project == null)
                    return NotFound(new { code = "git_resource_not_found", message = "当前工作区不是有效的 Git 仓库。" });
                return await action(service, ws, project, actor);
            });

    private async Task<IActionResult> ExecuteAsync(
        string workspaceId,
        WorkspaceAccessPolicy minPolicy,
        bool requireManage,
        string[] allowedQueryKeys,
        CancellationToken ct,
        Func<WorkspaceGitWorktreeService, GitWorkspace, string, Task<IActionResult>> action)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        if (User.Identity?.AuthenticationType == ExternalAccessTokenAuthentication.Scheme) return Forbid();

        var service = ResolveService();
        try
        {
            var auth = await service.AuthorizeAsync(workspaceId, actor, minPolicy, requireManage, ct);
            if (auth.Status == WorktreeAuthStatus.ManageDenied)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    code = "git_manage_denied",
                    message = "需要工作区 Git 管理权限（ws:git.manage）才能执行工作树管理操作。"
                });
            }
            if (auth.Status != WorktreeAuthStatus.Authorized || auth.Workspace is not { } ws)
                return Forbid();

            foreach (var (name, values) in Request.Query)
            {
                if ((name != "rootId" && !allowedQueryKeys.Contains(name, StringComparer.Ordinal)) ||
                    values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
                {
                    return BadRequest(new { code = "invalid_git_argument", message = "请求参数无效。" });
                }
            }

            if (Request.Query["rootId"].FirstOrDefault() is { } queryRootId && queryRootId != ws.RootId)
                return NotFound(new { code = "git_resource_not_found", message = "仓库 rootId 已失效或不存在，请刷新后重试。" });

            return await action(service, ws, actor);
        }
        catch (WorktreeOperationException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                code = ex.Code,
                message = ex.Message,
                reasons = ex.Details.Select(d => d.Code).ToArray(),
                details = ex.Details
            });
        }
        catch (ArgumentException)
        {
            return BadRequest(new { code = "invalid_git_argument", message = "请求参数无效。" });
        }
        catch (GitReadException ex) when (ex.Code == "git_timeout")
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                code = "git_timeout",
                message = "读取仓库工作树超时，请稍后重试。"
            });
        }
        catch (GitReadException ex) when (ex.Code == "git_commit_unavailable")
        {
            return NotFound(new { code = "git_resource_not_found", message = "找不到指定的提交或工作树。" });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or RegexMatchTimeoutException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "git_unavailable",
                message = "暂时无法访问仓库工作树，请检查项目目录和 Git 安装后重试。"
            });
        }
    }

    private static bool ParseOptionalBool(string? value, string name)
    {
        if (value == null) return false;
        if (bool.TryParse(value, out var parsed)) return parsed;
        throw new WorktreeOperationException(400, "invalid_git_argument", $"参数 {name} 必须是布尔值。");
    }

    private static int ParseOptionalInt(string? value, string name)
    {
        if (value == null) return 0;
        if (int.TryParse(value, out var parsed) && parsed >= 0) return parsed;
        throw new WorktreeOperationException(400, "invalid_git_argument", $"参数 {name} 必须是非负整数。");
    }
}
