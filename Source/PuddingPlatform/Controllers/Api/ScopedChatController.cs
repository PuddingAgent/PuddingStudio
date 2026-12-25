using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingChatScope;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatform.Controllers.Api;

public sealed record EnsureScopedRequest(string Scope, string AgentId, string? TaskId = null,
    string? SessionId = null, int? MessageLimit = null);

[Authorize]
[ApiController]
[Route("api/workspaces/{workspaceId}/sessions")]
public sealed class ScopedChatController(IScopedChatSessionService sessions, ConversationOpenQueryService query) : ControllerBase
{
    [HttpPost("ensure-scoped")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    public async Task<IActionResult> Ensure(string workspaceId, [FromBody] EnsureScopedRequest request, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } owner) return Unauthorized();
        SessionScope? scope = request.Scope switch
        {
            "resident" or "ResidentMain" => SessionScope.ResidentMain,
            "task" or "TaskBound" => SessionScope.TaskBound,
            _ => null,
        };
        if (scope is null) return BadRequest(new { code = "invalid_scope" });
        var readOnly = HttpContext.Features.Get<AuthorizedWorkspace>()?.Level == WorkspaceAccessPolicy.ReadOnly;
        if (readOnly && scope == SessionScope.TaskBound)
            return WorkspaceRouteAuthorizationFilter.Denied(workspaceId, readOnly: true);
        var key = new ScopedSessionKey(workspaceId, owner, scope.Value, request.AgentId, request.TaskId);
        if (!key.IsValid) return BadRequest(new { code = "invalid_scope" });

        var binding = await sessions.EnsureSessionAsync(key, request.SessionId, ct);
        if (binding is null && readOnly && request.SessionId is null)
            return WorkspaceRouteAuthorizationFilter.Denied(workspaceId, readOnly: true);
        if (binding is null) return NotFound(new { code = "conversation_not_found" });
        var snapshot = await query.OpenAsync(binding.ConversationId, request.MessageLimit, ct);
        return Ok(new
        {
            sessionId = binding.SessionId,
            conversationId = binding.ConversationId,
            scope = binding.Scope.ToString(),
            readOnly = binding.ReadOnly,
            snapshot,
        });
    }
}
