using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>任务 ↔ 标签 多选关联（同一任务可贴多个标签）。</summary>
[Table("workspace_task_label_links")]
public sealed class WorkspaceTaskLabelLinkEntity
{
    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("task_id")]
    public string TaskId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("label_id")]
    public string LabelId { get; set; } = string.Empty;

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }
}
