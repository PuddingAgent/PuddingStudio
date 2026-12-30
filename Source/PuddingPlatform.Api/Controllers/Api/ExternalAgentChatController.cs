using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatform.Controllers.Api;

[ApiController]
[Authorize]
[Route("api/workspaces/{workspaceId}/external-chats")]
public sealed class ExternalAgentChatController(IExternalAgentChatQueries db, ExternalAgentDirectory agents, IMessageSystem messages) : ControllerBase
{
    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    private async Task<bool> HasAccessAsync(string workspaceId, CancellationToken ct) =>
        UserId is { } user && await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, user, WorkspaceAccessPolicy.Write, ct) is not null;

    [HttpGet]
    public async Task<IActionResult> Contacts(string workspaceId, CancellationToken ct) =>
        await HasAccessAsync(workspaceId, ct) ? Ok(await agents.ListAsync(workspaceId, ct)) : Forbid();

    [HttpGet("{agentId}/turns")]
    public async Task<IActionResult> History(string workspaceId, string agentId, long? before, CancellationToken ct)
    {
        if (before is <= 0) return BadRequest();
        if (!await HasAccessAsync(workspaceId, ct)) return Forbid();
        var conversation = Conversation(workspaceId, agentId);
        var rows = await (
            from message in db.RoomMessages.AsNoTracking()
            join delivery in db.MessageDeliveries.AsNoTracking() on message.MessageId equals delivery.MessageId
            join result in db.ExternalAgentDelegationResults.AsNoTracking() on message.MessageId equals result.MessageId into results
            from reply in results.DefaultIfEmpty()
            where message.WorkspaceId == workspaceId && message.RoomId == ExternalAgentDirectory.UserChatRoom
                && message.FromKind == MessageEndpointKinds.User && message.FromId == UserId
                && delivery.WorkspaceId == workspaceId && delivery.TargetKind == MessageEndpointKinds.ExternalAgent && delivery.TargetId == agentId
                && message.ConversationId == conversation && (before == null || message.Id < before)
            orderby message.Id descending
            select new { sequence = message.Id, message.MessageId, text = message.Content, message.CreatedAt,
                state = reply == null ? "queued" : reply.State, reply = reply == null ? null : reply.Text,
                reason = reply == null ? null : reply.Reason })
            .Take(51).ToListAsync(ct);
        var items = rows.Take(50).Reverse().ToArray();
        return Ok(new { items, before = rows.Count > 50 ? (long?)items[0].sequence : null });
    }

    [HttpPost("{agentId}/turns")]
    public async Task<IActionResult> Send(string workspaceId, string agentId, SendExternalChatTurn input, CancellationToken ct)
    {
        if (input.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 16000) return BadRequest();
        if (!await HasAccessAsync(workspaceId, ct)) return Forbid();
        var conversation = Conversation(workspaceId, agentId);
        var id = Digest(conversation, input.OperationId.ToString("N"));
        var saved = db.RoomMessages.AsNoTracking().Where(m => m.MessageId == id).Select(m => m.Content);
        var existing = await saved.SingleOrDefaultAsync(ct);
        if (existing is not null) return Receipt(id, existing, input.Text);

        var registered = await agents.ListAsync(workspaceId, ct);
        if (!registered.Any(a => a.AgentId == agentId)) return NotFound();
        try
        {
            await messages.SendAsync(new MessageEnvelope {
                MessageId = id, ConversationId = conversation, CorrelationId = id,
                From = new MessageAddress { Kind = MessageEndpointKinds.User, Id = UserId!, WorkspaceId = workspaceId },
                To = [new MessageAddress { Kind = MessageEndpointKinds.ExternalAgent, Id = agentId, WorkspaceId = workspaceId }],
                RoomId = ExternalAgentDirectory.UserChatRoom, Audience = MessageAudiences.Direct,
                Visibility = MessageVisibilities.Private, Content = input.Text,
                Metadata = new Dictionary<string, string> { [MessageDeliveryPolicy.IntentMetadataKey] = MessageIntents.Delegate },
            }, ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent request may already have committed this turn.
            existing = await saved.SingleOrDefaultAsync(ct);
            if (existing is null) throw;
            return Receipt(id, existing, input.Text);
        }
        return Receipt(id, await saved.SingleAsync(ct), input.Text);
    }

    private IActionResult Receipt(string id, string saved, string requested) => saved == requested
        ? Accepted(new { messageId = id }) : Conflict(new { code = "chat.operation_conflict" });

    private string Conversation(string workspaceId, string agentId) => Digest(ExternalAgentDirectory.UserChatRoom, workspaceId, UserId!, agentId);
    private static string Digest(params string[] parts) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
}

public sealed record SendExternalChatTurn(Guid OperationId, string Text);
