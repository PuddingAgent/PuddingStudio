using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>工作项排期 / 里程碑（时间维归组容器）。</summary>
[Table("workspace_task_milestones")]
public sealed class WorkspaceTaskMilestoneEntity
{
    [Key, Required, MaxLength(64), Column("milestone_id")]
    public string MilestoneId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, MaxLength(120), Column("title")]
    public string Title { get; set; } = string.Empty;

    [MaxLength(2000), Column("description")]
    public string? Description { get; set; }

    [Column("target_date_utc")]
    public DateTimeOffset? TargetDateUtc { get; set; }

    [Required, MaxLength(16), Column("status")]
    public string Status { get; set; } = "active";

    [Column("sort_order")]
    public long SortOrder { get; set; }

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
