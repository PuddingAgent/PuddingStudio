using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using PuddingCode.Configuration;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Models;

namespace PuddingPlatform.Controllers.Api;

// Never echo process diagnostics or file paths from discovery/storage exceptions.
internal sealed class ModelConfigErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var (status, error) = context.Exception switch
        {
            ModelConfigException ex => (400, ex.Message),
            KeyNotFoundException => (404, "找不到指定条目，请刷新列表。"),
            ModelConfigConflictException => (409, "标识已存在或内容已变更，请刷新列表后重试。"),
            TimeoutException => (504, "读取模型列表超时，请稍后重试。"),
            InvalidOperationException => (502, "无法读取模型列表，请检查本机工具后重试。"),
            IOException or InvalidDataException or JsonException or UnauthorizedAccessException =>
                (500, "无法读取或保存模型配置，请联系管理员检查后重试。"),
            _ => (0, "")
        };
        if (status == 0) return;
        context.Result = new ObjectResult(new { error }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}

/// <summary>GET /api/llm/model-catalog returns UnifiedModel[] with public metadata only.</summary>
[ApiController, Authorize, ModelConfigErrors]
[Route("api/llm/model-catalog")]
public sealed class UnifiedModelCatalogController(IUnifiedModelCatalog catalog) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<UnifiedModel>> List(CancellationToken ct) => catalog.ListAsync(ct);
}

/// <summary>
/// /api/llm/cli-providers (admin only). POST creates, PUT fully replaces settings including models.
/// Set isEnabled=true to authorize a scanned driver. Omit executable/node for server selection.
/// POST scan returns SystemCliTool[]. POST {providerId}/refresh returns the merged CliProvider.
/// </summary>
[ApiController, Authorize(Roles = "admin"), ModelConfigErrors]
[Route("api/llm/cli-providers")]
public sealed class CliProvidersController(CliProviderService service) : ControllerBase
{
    [HttpPost("scan")]
    public IReadOnlyList<SystemCliTool> Scan() => service.Scan();

    [HttpGet]
    public Task<IReadOnlyList<CliProvider>> List(CancellationToken ct) => service.ListAsync(ct);

    [HttpGet("{providerId}")]
    public Task<CliProvider> Get(string providerId, CancellationToken ct) => service.GetAsync(providerId, ct);

    [HttpPost]
    public Task<CliProvider> Create([FromBody] CliProvider body, CancellationToken ct) => service.SaveAsync(null, body, ct);

    [HttpPut("{providerId}")]
    public Task<CliProvider> Update(string providerId, [FromBody] CliProvider body, CancellationToken ct) =>
        service.SaveAsync(providerId, body, ct);

    [HttpPost("{providerId}/refresh")]
    public Task<CliProvider> Refresh(string providerId, CancellationToken ct) => service.RefreshAsync(providerId, ct);

    [HttpDelete("{providerId}")]
    public async Task<IActionResult> Delete(string providerId, CancellationToken ct)
    {
        await service.DeleteAsync(providerId, ct);
        return NoContent();
    }
}

/// <summary>/api/llm/model-pools. Authenticated reads, admin writes. POST/PUT use ModelPool, scope/isSystem are server-owned.</summary>
[ApiController, Authorize, ModelConfigErrors]
[Route("api/llm/model-pools")]
public sealed class GlobalModelPoolsController(GlobalModelPoolService service) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<ModelPool>> List(CancellationToken ct) => service.ListAsync(ct);

    [HttpGet("{poolId}")]
    public async Task<ModelPool> Get(string poolId, CancellationToken ct) =>
        (await service.ListAsync(ct)).SingleOrDefault(p => p.PoolId == poolId) ?? throw new KeyNotFoundException();

    [HttpPost, Authorize(Roles = "admin")]
    public Task<ModelPool> Create([FromBody] ModelPool body, CancellationToken ct) => service.SaveAsync(null, body, ct);

    [HttpPut("{poolId}"), Authorize(Roles = "admin")]
    public Task<ModelPool> Update(string poolId, [FromBody] ModelPool body, CancellationToken ct) =>
        service.SaveAsync(poolId, body, ct);

    [HttpDelete("{poolId}"), Authorize(Roles = "admin")]
    public async Task<IActionResult> Delete(string poolId, CancellationToken ct)
    {
        await service.DeleteAsync(poolId, ct);
        return NoContent();
    }
}

/// <summary>
/// /api/workspaces/{workspaceId}/model-pools. GET lists effective pools. POST ModelPool (version 0)
/// creates a local pool or overrides an inherited ID. PUT requires current version in the body.
/// DELETE {poolId}?expectedVersion=N removes the workspace row and restores inheritance. Stale writes return 409.
/// </summary>
[ApiController, Authorize, ModelConfigErrors]
[Route("api/workspaces/{workspaceId}/model-pools")]
public sealed class WorkspaceModelPoolsController(WorkspaceModelPoolStore store, IModelPoolResolver resolver) : ControllerBase
{
    [HttpGet, RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    public Task<IReadOnlyList<ModelPool>> List(string workspaceId, CancellationToken ct) =>
        resolver.ListAsync(workspaceId, ct);

    [HttpGet("{poolId}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    public async Task<ModelPool> Get(string workspaceId, string poolId, CancellationToken ct) =>
        (await resolver.ListAsync(workspaceId, ct)).SingleOrDefault(p => p.PoolId == poolId) ?? throw new KeyNotFoundException();

    /// <summary>Static preview for the editor. No private provider defaults or live occupancy.</summary>
    [HttpGet("{poolId}/candidates"), RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    public async Task<IActionResult> Candidates(string workspaceId, string poolId, CancellationToken ct)
    {
        var resolved = await resolver.ResolveAsync(workspaceId, poolId, ct) ?? throw new KeyNotFoundException();
        return Ok(resolved.Candidates.Select(c => new
        {
            c.Member.MemberId, c.Model.SourceKind, c.Model.ProviderId, c.Model.ModelId, c.MaxConcurrent
        }));
    }

    [HttpPost, RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<ModelPool> Create(string workspaceId, [FromBody] ModelPool body, CancellationToken ct) =>
        store.SaveAsync(workspaceId, null, body, ct);

    [HttpPut("{poolId}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public Task<ModelPool> Update(string workspaceId, string poolId, [FromBody] ModelPool body, CancellationToken ct) =>
        store.SaveAsync(workspaceId, poolId, body, ct);

    [HttpDelete("{poolId}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public async Task<IActionResult> Delete(string workspaceId, string poolId, [FromQuery] long expectedVersion,
        CancellationToken ct)
    {
        await store.DeleteAsync(workspaceId, poolId, expectedVersion, ct);
        return NoContent();
    }
}
