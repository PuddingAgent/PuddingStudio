using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

/// <summary>工作项模块目录（单归属多级树，限深见 TaskModuleRules.MaxDepth）。</summary>
[Table("workspace_task_modules")]
public sealed class WorkspaceTaskModuleEntity
{
    [Key, Required, MaxLength(64), Column("module_id")]
    public string ModuleId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [MaxLength(64), Column("parent_module_id")]
    public string? ParentModuleId { get; set; }

    [Required, MaxLength(120), Column("name")]
    public string Name { get; set; } = string.Empty;

    [MaxLength(64), Column("icon")]
    public string? Icon { get; set; }

    [Column("sort_order")]
    public long SortOrder { get; set; }

    [Required, Column("default_write_scopes_json")]
    public string DefaultWriteScopesJson { get; set; } = "[]";

    [Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
