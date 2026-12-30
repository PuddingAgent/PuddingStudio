using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

// The last event for a workspace/card/peer is the current discussion grant.
[Table("task_peer_access_events")]
public sealed class TaskPeerAccessEventEntity
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("workspace_id")] public required string WorkspaceId { get; set; }
    [Column("task_id")] public required string TaskId { get; set; }
    [Column("agent_id")] public required string AgentId { get; set; }
    [Column("manager_id")] public required string ManagerId { get; set; }
    [Column("granted")] public required bool Granted { get; set; }
    [Column("created_at_utc")] public required DateTimeOffset CreatedAtUtc { get; set; }
}
