using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace PuddingPlatform.Data.Entities;

[Table("agent_user_questions")]
[Index(nameof(OwnerUserId), nameof(Status), nameof(WorkspaceId), nameof(CreatedAtUtc), Name = "ix_user_questions_inbox")]
public sealed class AgentUserQuestionEntity
{
    [Key, Column("question_id")] public required string QuestionId { get; init; }
    [Column("workspace_id")] public required string WorkspaceId { get; init; }
    [Column("owner_user_id")] public required string OwnerUserId { get; init; }
    [Column("agent_id")] public required string AgentId { get; init; }
    [Column("agent_name")] public required string AgentName { get; init; }
    [Column("agent_source_kind")] public required string AgentSourceKind { get; init; }
    [Column("session_id")] public required string SessionId { get; init; }
    [Column("task_id")] public string? TaskId { get; init; }
    [Column("title")] public required string Title { get; init; }
    [Column("description")] public required string Description { get; init; }
    [Column("images_json")] public required string ImagesJson { get; init; }
    [Column("questions_json")] public required string QuestionsJson { get; init; }
    [Column("status")] public string Status { get; set; } = "pending";
    [Column("answer_json")] public string? AnswerJson { get; set; }
    [Column("idempotency_key")] public string? IdempotencyKey { get; set; }
    [Column("resolved_by_client")] public string? ResolvedByClient { get; set; }
    [Column("resolved_by_user_id")] public string? ResolvedByUserId { get; set; }
    [Column("delivery_state")] public string? DeliveryState { get; set; }
    [Column("delivered_message_id")] public string? DeliveredMessageId { get; set; }
    [Column("created_at_utc")] public long CreatedAtUtc { get; init; }
    [Column("answered_at_utc")] public long? AnsweredAtUtc { get; set; }

    public static Task EnsureCreatedAsync(PlatformDbContext db, CancellationToken ct) =>
        !db.Database.IsSqlite() ? Task.CompletedTask : db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS agent_user_questions (
                question_id TEXT PRIMARY KEY NOT NULL, workspace_id TEXT NOT NULL, owner_user_id TEXT NOT NULL,
                agent_id TEXT NOT NULL, agent_name TEXT NOT NULL, agent_source_kind TEXT NOT NULL,
                session_id TEXT NOT NULL, task_id TEXT, title TEXT NOT NULL, description TEXT NOT NULL,
                images_json TEXT NOT NULL, questions_json TEXT NOT NULL, status TEXT NOT NULL,
                answer_json TEXT, idempotency_key TEXT, resolved_by_client TEXT, resolved_by_user_id TEXT,
                delivery_state TEXT, delivered_message_id TEXT, created_at_utc INTEGER NOT NULL, answered_at_utc INTEGER
            );
            CREATE INDEX IF NOT EXISTS ix_user_questions_inbox
                ON agent_user_questions(owner_user_id, status, workspace_id, created_at_utc);
            """, ct);
}
