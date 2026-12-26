namespace PuddingCode.Tasks;

public enum TaskDependencyEvaluationState
{
    Satisfied,
    Waiting,
    Broken,
}

public sealed record TaskDependency
{
    public string? PredecessorDisplayKey { get; init; }
    public string? SuccessorDisplayKey { get; init; }
    public required string DependencyId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string PredecessorTaskId { get; init; }
    public required string SuccessorTaskId { get; init; }
    public string Condition { get; init; } = "on_completed";
    public bool AllowEarlyResearch { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record TaskDependencyEvaluation
{
    public required string WorkspaceId { get; init; }
    public required string TaskId { get; init; }
    public required TaskDependencyEvaluationState State { get; init; }
    public required IReadOnlyList<string> WaitingOnTaskIds { get; init; }
    public required IReadOnlyList<string> BrokenByTaskIds { get; init; }
    public string ReasonCode => State switch
    {
        TaskDependencyEvaluationState.Satisfied => "dependencies_satisfied",
        TaskDependencyEvaluationState.Waiting => "waiting_dependency",
        TaskDependencyEvaluationState.Broken => "dependency_terminal_without_completion",
        _ => "dependency_unknown",
    };
}

public sealed record TaskDependencyEdit(IReadOnlyList<string> Ids, bool Replace, bool AllowEarlyResearch)
{
    public static TaskDependencyEdit? From(IReadOnlyList<string>? ids, bool replace, bool early) =>
        ids != null ? new(ids, replace, early) : replace
            ? throw new TaskStoreException(TaskErrorCode.TaskDependencyInvalid, "请提供前置任务列表，清空时传空数组。")
            : null;
}

public sealed record TaskDependencyResult(string TaskId, int Version, TaskDependency[] Dependencies,
    TaskDependencyEvaluation Evaluation, string[] UnlockedTaskIds);

public interface ITaskDagActions
{
    Task<object> DagGraphAsync(string workspaceId, string? parent, bool includeTerminal, CancellationToken ct);
    Task<TaskDependencyResult> ReplaceDependenciesAsync(string workspaceId, string taskId, IReadOnlyList<string> ids,
        bool early, int? expectedVersion, CancellationToken ct);
    Task<bool> RemoveDependencyAsync(string workspaceId, string taskId, string predecessor, CancellationToken ct);
}

public interface ITaskDependencyStore
{
    Task<IReadOnlyList<TaskDependency>> ListWorkspaceDependenciesAsync(string workspaceId, CancellationToken ct = default);

    Task<TaskDependencyResult> ReplacePredecessorsAsync(string workspaceId, string taskId,
        IReadOnlyList<string> predecessorIds, bool allowEarlyResearch = false, CancellationToken ct = default,
        int? expectedVersion = null);

    Task<TaskDependency> AddAsync(string workspaceId, string predecessorTaskId, string successorTaskId,
        bool allowEarlyResearch, CancellationToken ct = default);

    Task<TaskDependency> AddAsync(
        string workspaceId,
        string predecessorTaskId,
        string successorTaskId,
        CancellationToken ct = default);

    Task<bool> RemoveAsync(
        string workspaceId,
        string dependencyId,
        CancellationToken ct = default);

    Task<IReadOnlyList<TaskDependency>> ListAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default);

    Task<TaskDependencyEvaluation> EvaluateAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default);
}

