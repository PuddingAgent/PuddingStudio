using PuddingChatScope;
using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services;

/// <summary>
/// Read-only catalog for workspace agent instances.
/// </summary>
public interface IWorkspaceAgentCatalog
{
    Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default);
}

public interface IChatAgentLookup
{
    Task<ChatAgentEntry?> FindChatAgentAsync(string workspaceId, string agentId, CancellationToken ct);
}

internal static class ChatAgentLookup
{
    // List-only catalogs retain their original contract. The file catalog also knows
    // task-only identities, which must never appear in the general listing.
    public static async Task<ChatAgentEntry?> FindChatAgentAsync(
        this IWorkspaceAgentCatalog catalog, string workspaceId, string agentId, CancellationToken ct)
    {
        if (catalog is IChatAgentLookup lookup) return await lookup.FindChatAgentAsync(workspaceId, agentId, ct);
        var agent = (await catalog.ListAgentsAsync(workspaceId, ct)).SingleOrDefault(a => a.AgentId == agentId);
        return agent is null ? null : new(agent.ChatIdentity(), agent.SourceTemplateId, agent.MainSessionId);
    }
}

public sealed record ChatAgentEntry(ChatAgent Identity, string? TemplateId, string? MainSessionId)
{
    public bool IsResident => Identity.IsResident;
}
