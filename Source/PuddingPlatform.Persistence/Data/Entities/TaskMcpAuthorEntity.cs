using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace PuddingPlatform.Data.Entities;

// Public attribution for existing posts after the client binding is permanently removed.
[Table("task_mcp_authors"), PrimaryKey(nameof(WorkspaceId), nameof(AgentId))]
public sealed class TaskMcpAuthorEntity
{
    [Column("workspace_id")] public required string WorkspaceId { get; init; }
    [Column("agent_id")] public required string AgentId { get; init; }
    [Column("display_name")] public required string DisplayName { get; set; }
}
