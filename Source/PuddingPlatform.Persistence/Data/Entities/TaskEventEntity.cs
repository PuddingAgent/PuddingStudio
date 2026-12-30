using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using PuddingCode.Tasks;

namespace PuddingPlatform.Data.Entities;

/// <summary>
/// TB-02: task_events 表实体 — 对应 PuddingCode.Tasks.TaskEvent。
/// 附加 long Id 自增主键；枚举存 int、时间存 DateTimeOffset、列名 snake_case。
/// </summary>
[Table("task_events")]
public class TaskEventEntity
{
    [Key, Column("id")]
    public long Id { get; set; }

    [Required, MaxLength(64), Column("event_id")]
    public string EventId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("task_id")]
    public string TaskId { get; set; } = string.Empty;

    [Required, MaxLength(64), Column("workspace_id")]
    public string WorkspaceId { get; set; } = string.Empty;

    [Required, Column("sequence")]
    public long Sequence { get; set; }

    [Required, Column("event_type")]
    public TaskEventType EventType { get; set; }

    [Column("actor_id")]
    public string? ActorId { get; set; }

    [NotMapped]
    public string? ActorName { get; set; }

    [Column("detail_json")]
    public string? DetailJson { get; set; }

    internal static string? WriteChanges(IReadOnlyList<TaskFieldChange>? changes) =>
        changes is { Count: > 0 } ? JsonSerializer.Serialize(changes) : null;

    internal static TaskFieldChange[]? ReadChanges(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<TaskFieldChange[]>(json); }
        catch (JsonException) { return null; } // 单条损坏的详情不能中断整页历史或订阅。
    }

    [MaxLength(64), Column("assignment_id")]
    public string? AssignmentId { get; set; }

    [MaxLength(64), Column("agent_id")]
    public string? AgentId { get; set; }

    [MaxLength(64), Column("delivery_id")]
    public string? DeliveryId { get; set; }

    [MaxLength(64), Column("execution_id")]
    public string? ExecutionId { get; set; }

    [MaxLength(64), Column("session_id")]
    public string? SessionId { get; set; }

    [Column("origin")]
    public TaskOrigin? Origin { get; set; }

    [Column("priority")]
    public TaskPriority? Priority { get; set; }

    [Column("notify_user_id")]
    public string? NotifyUserId { get; set; }

    [Column("decision_code")]
    public string? DecisionCode { get; set; }

    [Column("next_eligible_at_utc")]
    public DateTimeOffset? NextEligibleAtUtc { get; set; }

    [MaxLength(64), Column("trace_id")]
    public string? TraceId { get; set; }

    [MaxLength(64), Column("correlation_id")]
    public string? CorrelationId { get; set; }

    [MaxLength(64), Column("causation_id")]
    public string? CausationId { get; set; }

    [Required, Column("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; }
}
