using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingConversationReadModel;

public enum AgentPeekDetailLevel { Summary, Recent, Delta }

/// <summary>Trusted keys resolved by the owner of the turn or the parent session, never supplied by a peer.</summary>
public sealed record AgentPeekTarget(string WorkspaceId, string SessionId, string RunId, string? TurnId,
    string RuntimeKind, string Status, long ElapsedMs, bool IsChild = false);

public interface IAgentPeekService
{
    Task<AgentPeekSnapshot?> ReadAsync(AgentPeekTarget target, AgentPeekQuery query, CancellationToken ct);
}

public sealed record AgentPeekQuery(AgentPeekDetailLevel Level, long? SinceSeq, int Limit)
{
    public static AgentPeekQuery Parse(string? detailLevel, long? sinceSeq, int? limit)
    {
        var level = detailLevel switch
        {
            null or "summary" => AgentPeekDetailLevel.Summary,
            "recent" => AgentPeekDetailLevel.Recent,
            "delta" when sinceSeq >= 0 => AgentPeekDetailLevel.Delta,
            _ => throw new ArgumentException("请选择 summary、recent 或 delta。增量查询需要上次的 since_seq。")
        };
        if (sinceSeq < 0 || limit < 1) throw new ArgumentException("游标不能为负数，条数至少为 1。");
        return new(level, level == AgentPeekDetailLevel.Delta ? sinceSeq : null, Math.Min(limit ?? 5, 20));
    }
}

// Deliberately no raw payload, arguments, tool output, reasoning or transcript field.
public sealed record AgentPeekStep(long Seq, string Event, string? ToolName = null, string? Category = null,
    bool? Success = null, long? DurationMs = null, string? ErrorSummary = null)
{
    public static AgentPeekStep FromEvent(long seq, string type, JsonElement payload)
    {
        string? Field(string name) => payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        long? Number(string name) => payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt64(out var n) ? n : null;
        if (type is not ("tool.call.requested" or "tool.call.completed" or "tool.call.failed" or
            "subagent.tool.started" or "subagent.tool.completed" or "subagent.tool.failed"))
            return new(seq, type);
        var exit = Number("exitCode") ?? Number("exit_code");
        var failed = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("success", out var ok) &&
            ok.ValueKind == JsonValueKind.False;
        bool? success = type.EndsWith(".failed", StringComparison.Ordinal) ? false :
            type.EndsWith(".completed", StringComparison.Ordinal) ? !failed && exit is null or 0 : null;
        return new(seq, type, Field("name") ?? Field("toolName") ?? Field("tool_name"),
            Field("category"), success, Number("durationMs") ?? Number("duration_ms"),
            success == false ? exit == null ? "工具执行失败" : $"退出码 {exit}" : null);
    }
}

public sealed record AgentPeekLatency(long LlmMs, long ToolMs, long OverheadMs);

public sealed record AgentPeekSnapshot(string TargetKind, string RuntimeKind, string Status, long CursorSeq)
{
    public string? ActiveTaskId { get; init; }
    public string? CurrentGoal { get; init; }
    public string? CurrentAction { get; init; }
    public string? ProgressSummary { get; init; }
    public int? TurnRound { get; init; }
    public int? ToolCallCount { get; init; }
    public long? ElapsedMs { get; init; }
    public int? ActiveSubAgentCount { get; init; }
    public string? Worktree { get; init; }
    public string? Branch { get; init; }
    public string[]? WriteScopes { get; init; }
    public string[]? ArtifactRefs { get; init; }
    public AgentPeekLatency? Latency { get; init; }
    public IReadOnlyList<AgentPeekStep>? Recent { get; init; }
    public bool? Unchanged { get; init; }
    public string? CoordinationHint { get; init; }

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, Wire);

    public static string PreviewTail(string text) => TextBudget.TakeUtf8Tail(text, 512);

    private static string? Clip(string? value, int bytes = 128) =>
        value == null ? null : TextBudget.TakeUtf8Prefix(value, bytes);

    public AgentPeekSnapshot Project(AgentPeekQuery query)
    {
        if (query.SinceSeq == CursorSeq)
            return new(TargetKind, RuntimeKind, Status, CursorSeq) { Unchanged = true };
        var steps = query.Level == AgentPeekDetailLevel.Summary ? null : (Recent ?? [])
            .Where(s => s.Seq > (query.SinceSeq ?? -1) && s.Seq <= CursorSeq)
            .TakeLast(query.Limit)
            .Select(s => s with { Event = Clip(s.Event)!, ToolName = Clip(s.ToolName),
                Category = Clip(s.Category, 32), ErrorSummary = Clip(s.ErrorSummary, 160) }).ToArray();
        if (query.Level == AgentPeekDetailLevel.Delta)
            return new(TargetKind, RuntimeKind, Status, CursorSeq) { Recent = steps, Unchanged = false };
        return this with
        {
            CurrentGoal = Clip(CurrentGoal, 256),
            CurrentAction = Clip(CurrentAction),
            ProgressSummary = ProgressSummary == null ? null : PreviewTail(ProgressSummary),
            Worktree = Clip(Worktree, 512), Branch = Clip(Branch),
            WriteScopes = WriteScopes?.Take(16).Select(x => Clip(x, 256)!).ToArray(),
            ArtifactRefs = steps == null ? null : ArtifactRefs?.Take(8).Select(x => Clip(x, 256)!).ToArray(),
            Latency = steps == null ? null : Latency,
            Recent = steps
        };
    }
}
