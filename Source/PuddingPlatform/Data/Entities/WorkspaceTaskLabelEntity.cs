using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>工作项彩色标签（同工作区名称不区分大小写唯一）。</summary>
[Table("workspace_task_labels")]
public sealed class WorkspaceTaskLabelEntity
{
    [Key, Required, MaxLength(64), Column("label_id")]
    public string LabelId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, MaxLength(60), Column("name")]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(32), Column("color_token")]
    public string ColorToken { get; set; } = "gray";

    [Column("sort_order")]
    public long SortOrder { get; set; }

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
