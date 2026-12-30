using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services;

public interface IWorkspaceAgentDirectoryReader : IWorkspaceAgentCatalog
{
    Task<WorkspaceAgentDto?> GetAgentAsync(string workspaceId, string agentId, CancellationToken ct = default);
}

public interface IAgentReasoningSettings
{
    Task<WorkspaceAgentDto?> GetAgentAsync(string workspaceId, string agentId, CancellationToken ct = default);
    Task<WorkspaceAgentDto> UpdateReasoningEffortAsync(string workspaceId, string agentId, string? effort,
        CancellationToken ct = default);
}
