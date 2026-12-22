using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>用户收藏的自定义任务组合筛选视图（左侧导航栏快捷入口）。</summary>
[Table("workspace_saved_task_views")]
public sealed class WorkspaceTaskSavedViewEntity
{
    [Key, Required, MaxLength(64), Column("view_id")]
    public string ViewId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, MaxLength(128), Column("owner_id")]
    public string OwnerId { get; set; } = string.Empty;

    [Required, MaxLength(120), Column("name")]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(4000), Column("filter_json")]
    public string FilterJson { get; set; } = string.Empty;

    [Column("sort_order")]
    public long SortOrder { get; set; }

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
