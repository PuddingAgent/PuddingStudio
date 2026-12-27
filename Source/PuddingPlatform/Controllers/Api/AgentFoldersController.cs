using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

[Authorize]
[ApiController]
[WorkspaceEvidenceAccess]
[Route("api/workspaces/{workspaceId}/agent-folders")]
public sealed class AgentFoldersController(WorkspaceAgentFileService agents) : ControllerBase
{
    public sealed record FolderRequest(string Name, string? ParentId, int SortOrder = 0);
    public sealed record MembershipRequest(string? FolderId);

    [HttpGet]
    public Task<List<AgentFolder>> List(string workspaceId, CancellationToken ct) =>
        agents.ListFoldersAsync(workspaceId, ct);

    [HttpPost]
    public Task<IActionResult> Create(string workspaceId, FolderRequest request, CancellationToken ct) =>
        Write(async () => Ok(await agents.SaveFolderAsync(workspaceId, null,
            request.Name, request.ParentId, request.SortOrder, ct)));

    [HttpPut("{id}")]
    public Task<IActionResult> Update(string workspaceId, string id, FolderRequest request, CancellationToken ct) =>
        Write(async () => Ok(await agents.SaveFolderAsync(workspaceId, id,
            request.Name, request.ParentId, request.SortOrder, ct)));

    [HttpDelete("{id}")]
    public Task<IActionResult> Delete(string workspaceId, string id, CancellationToken ct) =>
        Write(async () =>
        {
            await agents.DeleteFolderAsync(workspaceId, id, ct);
            return NoContent();
        });

    [HttpPut("/api/workspaces/{workspaceId}/agents/{agentId}/folder")]
    public Task<IActionResult> MoveAgent(string workspaceId, string agentId, MembershipRequest request, CancellationToken ct) =>
        Write(async () =>
        {
            await agents.MoveAgentAsync(workspaceId, agentId, request.FolderId, ct);
            return NoContent();
        });

    private async Task<IActionResult> Write(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (KeyNotFoundException) { return NotFound(new { message = "目录或智能体已不存在，请刷新后重试。" }); }
        catch (AgentFolderConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }
}
