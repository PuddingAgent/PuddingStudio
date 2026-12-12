using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace PuddingMemoryEngine.Data;

// Plans and their evidence are immutable. Decisions append records in the same transaction
// as the chapter change. One unique request key per source window survives queue replay.
public sealed class DreamPlan
{
    [Key] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    [JsonIgnore, Required] public string RequestKey { get; init; } = null!;
    public required string WorkspaceId { get; init; }
    public required string AgentId { get; init; }
    public required string Trigger { get; init; }
    public required string Mode { get; init; }
    public string? SessionId { get; init; }
    public long CreatedAt { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long DurationMs { get; init; }
    public int Scanned { get; init; }
    public int InputChars { get; init; }
    public int Rejected { get; init; }
    public int NextOffset { get; init; }
    public List<DreamChange> Changes { get; init; } = [];
}

public sealed class DreamChange
{
    [Key] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string PlanId { get; set; } = "";
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public required string Reason { get; init; }
    public required string Before { get; init; }
    public required string After { get; init; }
    public required string Evidence { get; init; }
    public string? SourceMessageId { get; init; }
    public string? SourceTurnId { get; init; }
    public string? ChapterId { get; init; }
    public string? OtherId { get; init; }
    public double Confidence { get; init; }
    [JsonIgnore, Required] public string Stamp { get; init; } = null!;
    public List<DreamDecision> Decisions { get; init; } = [];
}

public sealed class DreamDecision
{
    [Key] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ChangeId { get; set; } = "";
    public required string Action { get; init; }
    public required string Actor { get; init; }
    public long CreatedAt { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string? ResultId { get; init; }
    [JsonIgnore] public string? Stamp { get; init; }
    [JsonIgnore] public double? OldImportance { get; init; }
}

/// <summary>One durable trace per attempt. Store counts, safe operation labels and timings only.</summary>
public sealed class DreamRun
{
    [Key] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string WorkspaceId { get; init; } = "";
    public string AgentId { get; init; } = "";
    public string Trigger { get; init; } = "";
    public string Mode { get; init; } = "";
    public string? PlanId { get; set; }
    public string State { get; set; } = "running";
    public long StartedAt { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAt { get; set; }
    public int Total { get; set; }
    public int Scanned { get; set; }
    public int DuplicateCount { get; set; }
    public int Applied { get; set; }
    public int Skipped { get; set; }
    public List<DreamStep> Steps { get; init; } = [];
}

public sealed class DreamStep
{
    [Key] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string RunId { get; set; } = "";
    public int Sequence { get; init; }
    public long At { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string Stage { get; init; } = "";
    public string Detail { get; init; } = "";
}

internal static class DreamLedger
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS DreamRuns (
          Id TEXT PRIMARY KEY, WorkspaceId TEXT NOT NULL, AgentId TEXT NOT NULL, Trigger TEXT NOT NULL,
          Mode TEXT NOT NULL, PlanId TEXT, State TEXT NOT NULL, StartedAt INTEGER NOT NULL, UpdatedAt INTEGER NOT NULL,
          Total INTEGER NOT NULL, Scanned INTEGER NOT NULL, DuplicateCount INTEGER NOT NULL, Applied INTEGER NOT NULL, Skipped INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS IX_DreamRuns_Scope ON DreamRuns(WorkspaceId,AgentId,StartedAt DESC);
        CREATE TABLE IF NOT EXISTS DreamSteps (
          Id TEXT PRIMARY KEY, RunId TEXT NOT NULL REFERENCES DreamRuns(Id), Sequence INTEGER NOT NULL,
          At INTEGER NOT NULL, Stage TEXT NOT NULL, Detail TEXT NOT NULL, UNIQUE(RunId,Sequence));
        CREATE TABLE IF NOT EXISTS DreamPlans (
          Id TEXT PRIMARY KEY, RequestKey TEXT NOT NULL UNIQUE, WorkspaceId TEXT NOT NULL,
          AgentId TEXT NOT NULL, Trigger TEXT NOT NULL, Mode TEXT NOT NULL, SessionId TEXT,
          CreatedAt INTEGER NOT NULL, DurationMs INTEGER NOT NULL, Scanned INTEGER NOT NULL,
          InputChars INTEGER NOT NULL, Rejected INTEGER NOT NULL, NextOffset INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS IX_DreamPlans_Scope ON DreamPlans(WorkspaceId,AgentId,CreatedAt DESC);
        CREATE TABLE IF NOT EXISTS DreamChanges (
          Id TEXT PRIMARY KEY, PlanId TEXT NOT NULL REFERENCES DreamPlans(Id), Kind TEXT NOT NULL,
          Title TEXT NOT NULL, Reason TEXT NOT NULL, [Before] TEXT NOT NULL, [After] TEXT NOT NULL,
          Evidence TEXT NOT NULL, SourceMessageId TEXT, SourceTurnId TEXT, ChapterId TEXT,
          OtherId TEXT, Confidence REAL NOT NULL, Stamp TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS IX_DreamChanges_Plan ON DreamChanges(PlanId);
        CREATE INDEX IF NOT EXISTS IX_DreamChanges_Evidence ON DreamChanges(ChapterId,SourceMessageId);
        CREATE TABLE IF NOT EXISTS DreamDecisions (
          Id TEXT PRIMARY KEY, ChangeId TEXT NOT NULL REFERENCES DreamChanges(Id), Action TEXT NOT NULL,
          Actor TEXT NOT NULL, CreatedAt INTEGER NOT NULL, ResultId TEXT, Stamp TEXT, OldImportance REAL,
          UNIQUE(ChangeId,Action));
        CREATE INDEX IF NOT EXISTS IX_DreamDecisions_Result ON DreamDecisions(ResultId);
        """;
}
