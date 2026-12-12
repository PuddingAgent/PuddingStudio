using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingRuntime.Services.Messaging;

namespace PuddingHost.Services;

/// <summary>Resolve a tool-originated delivery under its verified source account, never under an agent id.</summary>
internal sealed class StudioCliInboxRouteResolver(StudioCliCatalog catalog, PlatformDbContext db,
    ChannelDevelopmentTrust trust, AgentMainSessionResolver sessions, IServiceProvider services) : ICliInboxRouteResolver
{
    public async Task<CliInboxRoute?> ResolveAsync(MessageInboxItem item, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var sender = item.From.Id;
        var target = item.Target.Id;
        var source = string.IsNullOrWhiteSpace(item.CausationId) ? null : await db.ChatExecutionCommands
            .AsNoTracking().Where(c => c.CommandId == item.CausationId && c.WorkspaceId == workspace &&
                c.SessionId == item.ConversationId && c.AgentInstanceId == sender)
            .Select(c => new { c.UserId, c.UserMessageId, c.MetadataJson }).SingleOrDefaultAsync(ct);

        // A missing/foreign account for a CLI binding is rejected by Find. Only an actual
        // built-in recipient may continue to API profile and model validation.
        if (catalog.Find(workspace, target, source?.UserId, out _) == null) return null;
        if (source?.UserId is not { } actor || item.ConversationId is not { } origin || sender == target)
            throw new UnauthorizedAccessException("无法核实发信会话。");
        var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(source.MetadataJson ?? "{}");
        var proof = trust.Verify(metadata, workspace, sender, origin, source.UserMessageId, actor);
        if (proof == null || proof.User != actor ||
            await trust.ResolveAsync(workspace, sender, proof.Source, ct) != actor ||
            await catalog.ContactAsync(workspace, actor, sender, sessions, ct) == null ||
            await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, sender, ct, false) != origin ||
            await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实发信账号或对方不在可联系的智能体中。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name);
    }
}
