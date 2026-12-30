using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>工作项结构化验收清单条目（逐条可勾验、可绑定实证）。</summary>
[Table("workspace_task_checklist_items")]
public sealed class WorkspaceTaskChecklistItemEntity
{
    [Key, Required, MaxLength(64), Column("item_id")]
    public string ItemId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("task_id")]
    public string TaskId { get; set; } = string.Empty;

    [Column("sort_order")]
    public long SortOrder { get; set; }

    [Required, MaxLength(200), Column("title")]
    public string Title { get; set; } = string.Empty;

    [Required, MaxLength(32), Column("check_kind")]
    public string CheckKind { get; set; } = "manual";

    [Required, MaxLength(16), Column("status")]
    public string Status { get; set; } = "pending";

    [MaxLength(1024), Column("evidence_ref")]
    public string? EvidenceRef { get; set; }

    [MaxLength(128), Column("verified_by")]
    public string? VerifiedBy { get; set; }

    [Column("verified_at_utc")]
    public DateTimeOffset? VerifiedAtUtc { get; set; }

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
