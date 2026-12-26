using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskDagNodeDto(string TaskId, string? ParentTaskId, string Title, string Status,
    string Priority, string TaskType, bool IsContainer, bool IsExternalAnchor, string? ParallelGroup, int WaveIndex,
    string DagState, string? CurrentStageKey, string? CurrentStageStatus, string? WaitingReason, string? PreferredAgentId,
    string[] WriteScopes, string[] PredecessorIds, string[] SuccessorIds, string[] WaitingOnTaskIds,
    string[] BrokenByTaskIds, bool OnCriticalPath, int Version,
    long TaskNumber, long? SubtaskNumber, string DisplayKey, string? DefectSeverity);

public sealed record TaskDagEdgeDto(string DependencyId, string PredecessorTaskId, string SuccessorTaskId,
    string Kind, string Condition, bool AllowEarlyResearch, bool Satisfied, bool Broken, string? PredecessorDisplayKey, string? SuccessorDisplayKey);
public sealed record TaskDagWaveDto(int WaveIndex, string[] TaskIds);
public sealed record TaskDagSummaryDto(int TotalNodes, int ReadyCount, int RunningCount,
    int WaitingDependencyCount, int BrokenCount, int CompletedCount);
public sealed record TaskDagResponseDto(string WorkspaceId, string? ParentTaskId, TaskDagNodeDto[] Nodes,
    TaskDagEdgeDto[] Edges, TaskDagWaveDto[] Waves, string[] ReadyFrontier, string[] CriticalPath,
    TaskDagForkJoinDto ForkJoin, TaskDagSummaryDto Summary);

internal static class TaskDagReader
{
    internal static async Task<TaskDagResponseDto> ReadAsync(PlatformDbContext db, string ws, string? parent,
        bool includeTerminal, bool includeExternalAnchors, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(snapshot, ct);
        var cards = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws)
            .OrderBy(t => t.TaskId).ToArrayAsync(ct);
        var edges = await TaskDependencyStore.EdgesAsync(db, ws, ct);
        var (nodes, graph) = await AnalyzeAsync(db, ws, cards, edges, parent, ct);
        var scope = cards.Where(t => parent == null || t.ParentTaskId == parent).Select(t => t.TaskId).ToHashSet();
        var visible = new HashSet<string>(scope);
        if (parent != null && includeExternalAnchors)
            visible.UnionWith(edges.Where(e => scope.Contains(e.SuccessorTaskId)).Select(e => e.PredecessorTaskId));
        if (!includeTerminal) visible.RemoveWhere(id => nodes.TryGetValue(id, out var n) && TaskStateMachine.IsTerminal(n.Status));
        var items = cards.Where(t => visible.Contains(t.TaskId)).Select(t =>
        {
            var n = nodes[t.TaskId];
            var pos = graph.Positions[t.TaskId];
            var reason = pos.DagState is "waiting_dependency" or "dependency_broken" ? pos.DagState :
                n.WaitingReason is "waiting_dependency" or "dependency_broken" ? null : n.WaitingReason;
            return new TaskDagNodeDto(t.TaskId, t.ParentTaskId, t.Title, TaskWireMaps.StatusToString(t.Status),
                TaskWireMaps.PriorityToString(t.Priority), t.TaskType, pos.IsContainer, !scope.Contains(t.TaskId),
                t.ParallelGroup, pos.WaveIndex, pos.DagState, n.CurrentStageKey, n.CurrentStageStatus,
                reason, t.PreferredAgentId, TaskWritePlans.Read(t.WritePlanJson)?.WriteScopes ?? [],
                pos.PredecessorIds, pos.SuccessorIds, pos.WaitingOnTaskIds, pos.BrokenByTaskIds, pos.OnCriticalPath, t.Version,
                t.TaskNumber, t.SubtaskNumber, t.DisplayKey, t.DefectSeverity);
        }).ToArray();
        var links = edges.Where(e => visible.Contains(e.PredecessorTaskId) && visible.Contains(e.SuccessorTaskId)
                && scope.Contains(e.SuccessorTaskId) && nodes.ContainsKey(e.PredecessorTaskId))
            .Select(e => new TaskDagEdgeDto(e.DependencyId, e.PredecessorTaskId, e.SuccessorTaskId, e.Kind,
                e.Condition, e.AllowEarlyResearch, nodes[e.PredecessorTaskId].Completed, nodes[e.PredecessorTaskId].Broken,
                e.PredecessorDisplayKey, e.SuccessorDisplayKey)).ToArray();
        var waves = items.GroupBy(n => n.WaveIndex).OrderBy(g => g.Key)
            .Select(g => new TaskDagWaveDto(g.Key, g.Select(n => n.TaskId).ToArray())).ToArray();
        int Count(string state) => items.Count(n => n.DagState == state);
        return new(ws, parent, items, links, waves, graph.ReadyFrontier, graph.CriticalPath.Where(visible.Contains).ToArray(),
            graph.ForkJoin, new(items.Length, graph.ReadyFrontier.Length, Count("running"), Count("waiting_dependency"),
                Count("dependency_broken"), Count("completed")));
    }

    internal static async Task<(Dictionary<string, TaskDagNode> Nodes, TaskDagAnalysis Graph)> AnalyzeAsync(
        PlatformDbContext db, string ws, WorkspaceTaskEntity[] cards, TaskDependency[] edges, string? parent, CancellationToken ct)
    {
        var stages = cards.All(t => t.DispatchPolicyTemplateId == null) ? [] : await StageStorage.Rows<TaskStage>(db,
            $"SELECT body Value FROM task_stages WHERE ws={ws} AND state NOT IN ('passed','skipped','pending') ORDER BY ordinal", ct);
        var current = stages.GroupBy(s => s.TaskId).ToDictionary(g => g.Key, g => g.First());
        var verified = await TaskDependencyStore.VerifiedArchivesAsync(db, ws, cards.Where(t =>
            t.Status == WorkspaceTaskStatus.Archived).Select(t => t.TaskId).ToArray(), ct);
        var nodes = cards.ToDictionary(t => t.TaskId, t =>
        {
            var stage = current.GetValueOrDefault(t.TaskId);
            return new TaskDagNode(t.TaskId, t.Status, t.ParentTaskId, stage?.StageKey, stage?.Status,
                stage?.WaitingReason, verified.Contains(t.TaskId), stage?.AwaitsHuman == true);
        });
        return (nodes, TaskDagAnalyzer.Analyze(nodes.Values, edges, parent));
    }
}
