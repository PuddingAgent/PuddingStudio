using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    private async Task<TaskDto> ToDtoAsync(WorkspaceTask task, CancellationToken ct) =>
        (await ToDtosAsync([task], ct))[0];

    private async Task<List<TaskDto>> ToDtosAsync(IReadOnlyList<WorkspaceTask> tasks, CancellationToken ct)
    {
        var views = await _views.ReadAsync(tasks, ct);
        var closed = tasks.Where(t => t.Status is WorkspaceTaskStatus.Closed or WorkspaceTaskStatus.Archived ||
                t.HistoricalUnverified)
            .Select(t => t.TaskId).ToArray();
        Dictionary<string, string?> decisions = [];
        if (closed.Length != 0)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            decisions = await db.TaskEvents.Where(e => closed.Contains(e.TaskId) &&
                    (e.EventType == TaskEventType.TaskClosed || e.EventType == TaskEventType.TaskReopened ||
                     e.EventType == TaskEventType.TaskCompleted &&
                        (e.DecisionCode == "stage_archive_passed" || e.DecisionCode == TaskConclusionGate.TodoCompleted)))
                .GroupBy(e => e.TaskId).Select(g => new { Id = g.Key, Code = g.OrderByDescending(e => e.Sequence).First().DecisionCode })
                .ToDictionaryAsync(e => e.Id, e => e.Code, ct);
        }
        var items = tasks.Select(t =>
        {
            var decision = decisions.GetValueOrDefault(t.TaskId);
            var dto = ToDto(t) with { ExecutionView = views[t.TaskId] };
            return decision switch
            {
                "qa.passed" => dto with { CloseDecision = decision, EndOutcome = "复测通过" },
                "triage.reject" => dto with { CloseDecision = decision, EndOutcome = "未立项" },
                "stage_archive_passed" => dto with { HistoricalUnverified = false, EndOutcome = "验收通过" },
                TaskConclusionGate.TodoCompleted => dto with
                    { HistoricalUnverified = false, CloseDecision = decision, EndOutcome = "已办结" },
                "todo_reopened" => dto,
                _ => dto with { CloseDecision = decision }
            };
        }).ToList();
        await AddChildCountsAsync(items, ct);
        await ProtectExecutionPathsAsync(items, ct);
        return items;
    }

    internal static TaskDto ToDto(WorkspaceTask t) => new()
    {
        TaskId = t.TaskId,
        TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
        WorkspaceId = t.WorkspaceId,
        Title = t.Title,
        Description = t.Description,
        AcceptanceCriteria = t.AcceptanceCriteria,
        RepositoryId = t.WritePlan?.RepositoryId,
        WriteScopes = t.WritePlan?.WriteScopes ?? (t.ReporterUserId != null ? [] : null),
        Worktree = t.WritePlan?.Worktree,
        Branch = t.WritePlan?.Branch,
        DeliveryRevision = t.DeliveryRevision,
        CurrentGateRunId = t.CurrentGateRunId,
        HistoricalUnverified = t.HistoricalUnverified,
        CanSubmitVerification = TaskStateMachine.CanSubmitVerification(t.Status) && t.ActiveAssignmentId == null && t.CurrentGateRunId == null,
        EndOutcome = t.HistoricalUnverified ? "历史未核验" : null,
        Status = TaskWireMaps.StatusToString(t.Status),
        AllowedTransitions = TaskCommandService.ManualTransitions(t),
        BoardColumn = ToBoardColumn(t.Status),
        Priority = TaskWireMaps.PriorityToString(t.Priority),
        ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
        PreferredAgentId = t.PreferredAgentId,
        NodeOverride = t.NodeOverride,
        TaskType = t.TaskType,
        WorkItemKind = TaskWireMaps.WorkItemKindToString(t.WorkItemKind),
        TriageState = t.TriageState,
        ReporterUserId = t.ReporterUserId,
        FoundInReleaseId = t.FoundInReleaseId,
        FoundInArtifactId = t.FoundInArtifactId,
        FixedInReleaseId = t.FixedInReleaseId,
        ModuleId = t.ModuleId,
        MilestoneId = t.MilestoneId,
        Resolution = t.Resolution.HasValue ? TaskWireMaps.ResolutionToString(t.Resolution.Value) : null,
        ConvertedToTaskId = t.ConvertedToTaskId,
        DefectSeverity = t.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(t.DefectSeverity.Value) : null,
        ParentTaskId = t.ParentTaskId,
        ParallelGroup = t.ParallelGroup,
        RequiredCapabilityIds = t.RequiredCapabilityIds,
        RequiredProviderId = t.RequiredProviderId,
        RequiredModelId = t.RequiredModelId,
        AllowAgentFallback = t.AllowAgentFallback,
        AutoDispatchEnabled = t.AutoDispatchEnabled,
        DispatchPolicyTemplateId = t.DispatchPolicyTemplateId,
        VerificationRulePackIds = t.VerificationRulePackIds,
        ActiveAssignmentId = t.ActiveAssignmentId,
        NotBeforeUtc = t.NotBeforeUtc,
        DueAtUtc = t.DueAtUtc,
        NextEligibleAtUtc = t.NextEligibleAtUtc,
        SortOrder = t.SortOrder,
        ProgressPercent = t.ProgressPercent,
        ProgressSummary = t.ProgressSummary,
        BlockerKind = t.BlockerKind,
        BlockerReason = t.BlockerReason,
        FailureCode = t.FailureCode,
        FailureReason = t.FailureReason,
        Origin = t.Origin.HasValue ? TaskWireMaps.OriginToString(t.Origin.Value) : null,
        Version = t.Version,
        CreatedBy = t.CreatedBy,
        UpdatedBy = t.UpdatedBy,
        CreatedAtUtc = t.CreatedAtUtc,
        UpdatedAtUtc = t.UpdatedAtUtc,
        CompletedAtUtc = t.CompletedAtUtc,
        FailedAtUtc = t.FailedAtUtc,
        ArchivedAtUtc = t.ArchivedAtUtc,
    };

    /// <summary>Cancelled/Closed/Archived 不占五列，看板列回退为状态 wire；其余走状态机五列投影。</summary>
    private static string ToBoardColumn(WorkspaceTaskStatus status)
        => TaskStateMachine.IsHistoryOnly(status)
            ? TaskWireMaps.StatusToString(status)
            : TaskWireMaps.BoardColumnToString(TaskStateMachine.ProjectBoardColumn(status));
}
