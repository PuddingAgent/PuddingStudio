using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using PuddingCode.Tasks;

namespace PuddingPlatform.Data.Entities;

/// <summary>
/// TB-02: workspace_tasks 表实体 — 对应 PuddingCode.Tasks.WorkspaceTask。
/// 枚举存 int、时间存 DateTimeOffset、列名 snake_case。
/// </summary>
[Table("workspace_tasks")]
public class WorkspaceTaskEntity
{
    [Key, Required, MaxLength(64), Column("task_id")]
    public string TaskId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Column("task_number")]
    public long TaskNumber { get; set; }

    [Column("subtask_number")]
    public long? SubtaskNumber { get; set; }

    [Column("display_key")]
    public string DisplayKey { get; set; } = string.Empty;

    [Required, Column("title")]
    public string Title { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Column("acceptance_criteria")]
    public string? AcceptanceCriteria { get; set; }

    [Column("acceptance_criteria_markdown")]
    public string? LockedCriteria { get; set; }

    [Column("test_spec_json")]
    public string? TestSpecJson { get; set; }

    [Column("test_spec_version")]
    public int TestSpecVersion { get; set; }

    [Column("implementer_actor_id")]
    public string? ImplementerActorId { get; set; }

    [Column("reviewer_actor_id")]
    public string? ReviewerActorId { get; set; }

    [MaxLength(64), Column("parallel_group")]
    public string? ParallelGroup { get; set; }

    [Column("write_plan_json")]
    public string? WritePlanJson { get; set; }

    [Required, Column("status")]
    public WorkspaceTaskStatus Status { get; set; }

    [Required, Column("priority")]
    public TaskPriority Priority { get; set; }

    [Required, Column("execution_window")]
    public TaskExecutionWindow ExecutionWindow { get; set; }

    [MaxLength(64), Column("preferred_agent_id")]
    public string? PreferredAgentId { get; set; }

    [Required, MaxLength(32), Column("work_item_kind")]
    public string WorkItemKind { get; set; } = "task";

    [Column("triage_state")]
    public string TriageState { get; set; } = "accepted";
    [Column("reporter_user_id")]
    public string? ReporterUserId { get; set; }
    [Column("found_in_release_id")]
    public string? FoundInReleaseId { get; set; }
    [Column("found_in_artifact_id")]
    public string? FoundInArtifactId { get; set; }
    [Column("fixed_in_release_id")]
    public string? FixedInReleaseId { get; set; }

    [MaxLength(64), Column("module_id")]
    public string? ModuleId { get; set; }

    [MaxLength(64), Column("milestone_id")]
    public string? MilestoneId { get; set; }

    [MaxLength(32), Column("resolution")]
    public string? Resolution { get; set; }

    [MaxLength(64), Column("converted_to_task_id")]
    public string? ConvertedToTaskId { get; set; }

    [MaxLength(32), Column("defect_severity")]
    public string? DefectSeverity { get; set; }

    [Required, MaxLength(64), Column("task_type")]
    public string TaskType { get; set; } = "general";

    [Required, Column("required_capabilities_json")]
    public string RequiredCapabilitiesJson { get; set; } = "[]";

    [MaxLength(64), Column("required_provider_id")]
    public string? RequiredProviderId { get; set; }

    [MaxLength(128), Column("required_model_id")]
    public string? RequiredModelId { get; set; }

    [Required, Column("allow_agent_fallback")]
    public bool AllowAgentFallback { get; set; }

    [Required, Column("auto_dispatch_enabled")]
    public bool AutoDispatchEnabled { get; set; }

    [Column("dispatch_policy_template_id")]
    public string? DispatchPolicyTemplateId { get; set; }

    [Column("verification_rule_pack_ids")]
    public string? VerificationRulePackIdsJson { get; set; }

    [MaxLength(64), Column("active_assignment_id")]
    public string? ActiveAssignmentId { get; set; }

    [Column("not_before_utc")]
    public DateTimeOffset? NotBeforeUtc { get; set; }

    [Column("due_at_utc")]
    public DateTimeOffset? DueAtUtc { get; set; }

    [Column("next_eligible_at_utc")]
    public DateTimeOffset? NextEligibleAtUtc { get; set; }

    [Required, Column("sort_order")]
    public long SortOrder { get; set; }

    [Column("progress_percent")]
    public int? ProgressPercent { get; set; }

    [Column("progress_summary")]
    public string? ProgressSummary { get; set; }

    [Column("blocker_kind")]
    public string? BlockerKind { get; set; }

    [Column("blocker_reason")]
    public string? BlockerReason { get; set; }

    [Column("failure_code")]
    public string? FailureCode { get; set; }

    [Column("failure_reason")]
    public string? FailureReason { get; set; }

    [Column("origin")]
    public TaskOrigin? Origin { get; set; }

    [Required, Column("version")]
    public int Version { get; set; } = 1;

    [Column("delivery_revision")]
    public long DeliveryRevision { get; set; } = 1;

    [Column("current_gate_run_id")]
    public string? CurrentGateRunId { get; set; }

    [Column("completion_receipt_id")]
    public string? CompletionReceiptId { get; set; }

    [Column("created_by")]
    public string? CreatedBy { get; set; }

    [Column("updated_by")]
    public string? UpdatedBy { get; set; }

    [Required, Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [Required, Column("updated_at_utc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }

    [Column("completed_at_utc")]
    public DateTimeOffset? CompletedAtUtc { get; set; }

    [Column("failed_at_utc")]
    public DateTimeOffset? FailedAtUtc { get; set; }

    [Column("archived_at_utc")]
    public DateTimeOffset? ArchivedAtUtc { get; set; }

    /// <summary>
    /// 母任务 ID（Stage 1 单层母/子层级，D1）；null = 顶层任务。
    /// 既有行保持 NULL（不做回填）；物理列追加在表末尾，EF 属性顺序不影响列序。
    /// </summary>
    [MaxLength(64), Column("parent_task_id")]
    public string? ParentTaskId { get; set; }
}
