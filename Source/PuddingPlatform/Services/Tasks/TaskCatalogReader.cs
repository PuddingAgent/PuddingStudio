using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskBoardCounts(int Waiting, int Attention, int Running, int Ready);
public sealed record TaskCatalogCounts(int Active, int Ended, int All, TaskBoardCounts Board);

internal sealed record TaskCatalogRow(WorkspaceTask Task, TaskExecutionView View, string? CloseDecision, string? Outcome, bool StageArchivePassed);
internal sealed record TaskCatalogSnapshot(IReadOnlyList<TaskCatalogRow> Items, string? NextCursor,
    TaskCatalogCounts Counts, bool IsComplete);
internal sealed record TaskCatalogFilters(string? Query, string? ExecutorId, string? Outcome, TaskPriority? Priority,
    bool OnlyBlocked, bool OnlyAutoDispatch, string? PreferredAgentId, string? BoardBucket, WorkspaceTaskStatus? Status,
    string? InboxActor, bool InboxAdmin, string? Branch, string? Workflow,
    DateTimeOffset? UpdatedFromUtc, DateTimeOffset? UpdatedBeforeUtc, string? DefectSeverity, TaskListOrder Order);

/// <summary>One workspace snapshot for the three list scopes and the four mutually exclusive columns.</summary>
internal sealed class TaskCatalogReader(IDbContextFactory<PlatformDbContext> factory, TaskExecutionViewReader views,
    TaskInboxReader inbox)
{
    private sealed record Decision(string TaskId, TaskEventType Kind, string? Code);
    private sealed record Step(string TaskId, string Title, string? Node);

    internal async Task<TaskCatalogSnapshot> ReadAsync(string workspace, string scope, TaskCatalogFilters filters,
        int limit, TaskListOrder.Cursor? after, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(tx, ct);
        var terms = (filters.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var search = terms.Length > 0;
        var tasks = db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspace && (filters.Priority == null || t.Priority == filters.Priority)
                && (filters.DefectSeverity == null || t.DefectSeverity == filters.DefectSeverity)
                && (filters.Status == null || t.Status == filters.Status)
                && (filters.PreferredAgentId == null || t.PreferredAgentId == filters.PreferredAgentId)
                && (!filters.OnlyBlocked || t.Status == WorkspaceTaskStatus.Blocked)
                && (!filters.OnlyAutoDispatch || t.AutoDispatchEnabled));
        // Branches and workflows are task-level facets, including history outside the latest runs.
        if (filters.Branch is { Length: > 0 } branch)
        {
            var branches = db.Database.SqlQuery<string>($"""
                SELECT r.task_id AS Value FROM pipeline_runs r JOIN pipeline_node_runs n USING(run_id)
                WHERE r.workspace_id={workspace} AND r.task_id IS NOT NULL AND n.git_branch_name={branch}
                """);
            tasks = tasks.Where(t => branches.Contains(t.TaskId) ||
                db.TaskExecutionBindings.Any(b => b.TaskId == t.TaskId && b.Branch == branch));
        }
        if (filters.Workflow is { Length: > 0 } workflow)
        {
            var workflows = db.Database.SqlQuery<string>($"""
                SELECT task_id AS Value FROM pipeline_runs WHERE workspace_id={workspace} AND task_id IS NOT NULL
                  AND (graph_id={workflow} OR run_id={workflow} OR title={workflow})
                """);
            tasks = tasks.Where(t => workflows.Contains(t.TaskId));
        }
        var complete = true;
        if (filters.InboxActor is { } actor)
        {
            var personal = await inbox.ReadSnapshotAsync(db, workspace, actor, filters.InboxAdmin, null, ct);
            complete = personal.IsComplete;
            var pending = personal.Items.Select(row => row.TaskId).ToArray();
            tasks = tasks.Where(t => pending.Contains(t.TaskId));
        }
        // The projection includes only classification, sort and search inputs. Large bodies stay
        // in SQLite on the normal polling path. Never apply a page limit before filtering.
        var candidates = await tasks
            .Select(t => new WorkspaceTask
            {
                TaskId = t.TaskId, WorkspaceId = t.WorkspaceId, Status = t.Status,
                TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
                CreatedAtUtc = t.CreatedAtUtc, Priority = t.Priority,
                CompletionReceiptId = t.CompletionReceiptId, ActiveAssignmentId = t.ActiveAssignmentId, NextEligibleAtUtc = t.NextEligibleAtUtc,
                UpdatedAtUtc = t.UpdatedAtUtc, Title = t.Title, Description = search ? t.Description : null,
                ProgressSummary = search ? t.ProgressSummary : null, FailureReason = search ? t.FailureReason : null,
                BlockerReason = search ? t.BlockerReason : null
            }).ToListAsync(ct);
        // Compare instants, not SQLite's textual DateTimeOffset representations. Range is [from, before).
        if (filters.UpdatedFromUtc != null || filters.UpdatedBeforeUtc != null)
            candidates.RemoveAll(t => t.UpdatedAtUtc < filters.UpdatedFromUtc || t.UpdatedAtUtc >= filters.UpdatedBeforeUtc);
        var sorted = filters.Order.Sort(candidates);
        var needsHistory = search || filters.ExecutorId != null || filters.Outcome != null;
        var facts = await views.ReadAsync(db, needsHistory ? candidates :
            candidates.Where(t => !TaskExecutionViewReader.Ended(t.Status)).ToList(), ct);
        complete &= facts.Values.All(v => v.IsComplete);
        var decisions = needsHistory ? await DecisionsAsync(db, workspace, null, ct) : [];
        var names = search ? await db.WorkspaceAgents.AsNoTracking()
            .Where(a => a.Workspace.WorkspaceId == workspace)
            .Select(a => new { a.AgentId, a.Name, a.DisplayName })
            .ToDictionaryAsync(a => a.AgentId, a => $"{a.DisplayName} {a.Name}", ct) : [];
        var steps = search && complete ? await db.Database.SqlQuery<Step>($"""
            SELECT r.task_id TaskId, r.title Title, n.title Node FROM pipeline_runs r
            LEFT JOIN pipeline_node_runs n USING(run_id)
            WHERE r.workspace_id={workspace} AND r.task_id IS NOT NULL
            """).ToListAsync(ct) : [];
        var byTask = steps.ToLookup(s => s.TaskId);

        bool Matches(WorkspaceTask task)
        {
            if (filters.BoardBucket != null && (TaskExecutionViewReader.Ended(task.Status) ||
                !filters.BoardBucket.Equals(facts[task.TaskId].BoardBucket, StringComparison.OrdinalIgnoreCase))) return false;
            if (!needsHistory) return true;
            ct.ThrowIfCancellationRequested();
            var view = facts[task.TaskId];
            var decision = decisions.GetValueOrDefault(task.TaskId);
            var result = Outcome(task.Status, decision, task.CompletionReceiptId);
            if (filters.Outcome != null && filters.Outcome != result) return false;
            // Only started executions count. A pending assignment or a preference is not an executor.
            var agents = view.ActiveExecutions.Count > 0
                ? view.ActiveExecutions.Select(e => e.AgentId).OfType<string>().Distinct().ToArray()
                : view.LastExecution?.AgentId is { } last ? new[] { last } : [];
            if (filters.ExecutorId != null && !agents.Contains(filters.ExecutorId)) return false;
            if (!search) return true;
            string?[] fields = [task.DisplayKey, task.Title, "#" + task.TaskId, task.Description, task.ProgressSummary,
                task.FailureReason, task.BlockerReason, task.Status.ToString(), decision?.Code, result,
                result == "讨论已结束" ? "讨论结束" : null, result is "验收通过" or "已办结" ? "已完成" : null,
                task.Status == WorkspaceTaskStatus.Archived ? "已归档" : null,
                view.BoardBucket switch
                {
                    "Ready" when view.AssignedPendingAgent != null || task.Status == WorkspaceTaskStatus.Assigned => "已派发·待接手",
                    "Ready" => "待办",
                    "Running" => "执行中",
                    "Waiting" => "等待处理",
                    "Attention" => "需要关注",
                    _ => "已结束"
                }];
            return terms.All(term =>
            {
                bool Hit(string? value) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
                return fields.Any(Hit) || agents.Any(id => Hit(id) || Hit(names.GetValueOrDefault(id))) ||
                    byTask[task.TaskId].Any(s => Hit(s.Title) || Hit(s.Node));
            });
        }

        var matches = sorted.Where(Matches).ToList();
        var buckets = matches.Where(t => !TaskExecutionViewReader.Ended(t.Status))
            .ToLookup(t => facts[t.TaskId].BoardBucket);
        var board = new TaskBoardCounts(buckets["Waiting"].Count(), buckets["Attention"].Count(),
            buckets["Running"].Count(), buckets["Ready"].Count());
        var active = board.Waiting + board.Attention + board.Running + board.Ready;
        var ended = matches.Count(t => TaskExecutionViewReader.Ended(t.Status));
        complete &= active + ended == matches.Count;
        var counts = new TaskCatalogCounts(active, ended, matches.Count, board);
        var window = matches.Where(t => scope == "all" || TaskExecutionViewReader.Ended(t.Status) == (scope == "ended"))
            .Where(t => after is not { } cursor || filters.Order.After(t, cursor))
            .Take(limit + 1).ToList();
        var ids = window.Take(limit).Select(t => t.TaskId).ToArray();
        var page = await SqliteWorkspaceTaskStore.ReadPageAsync(tx, workspace, ids, ct);
        if (!needsHistory)
        {
            var history = page.Values.Where(t => TaskExecutionViewReader.Ended(t.Status)).ToList();
            if (history.Count != 0)
            {
                foreach (var (id, view) in await views.ReadAsync(db, history, ct)) facts.Add(id, view);
                decisions = await DecisionsAsync(db, workspace, ids, ct);
                complete &= facts.Values.All(v => v.IsComplete);
            }
        }
        var rows = ids.Select(id =>
        {
            var decision = decisions.GetValueOrDefault(id);
            return new TaskCatalogRow(page[id], facts[id],
                TaskExecutionViewReader.Ended(page[id].Status) &&
                    (decision?.Kind == TaskEventType.TaskClosed || decision?.Code == TaskConclusionGate.TodoCompleted)
                    ? decision.Code : null, Outcome(page[id].Status, decision, page[id].CompletionReceiptId),
                decision?.Code == "stage_archive_passed");
        }).ToList();
        var next = window.Count > limit
            ? filters.Order.Next(window[limit - 1]) : null;
        return new(rows, next, counts, complete);
    }

    private static async Task<Dictionary<string, Decision>> DecisionsAsync(
        PlatformDbContext db, string workspace, string[]? ids, CancellationToken ct)
    {
        var events = db.TaskEvents.AsNoTracking().Where(e => e.WorkspaceId == workspace &&
            (e.EventType == TaskEventType.TaskClosed || e.EventType == TaskEventType.TaskCompleted ||
             e.EventType == TaskEventType.TaskCancelled || e.EventType == TaskEventType.TaskReopened));
        if (ids != null) events = events.Where(e => ids.Contains(e.TaskId));
        return await events.GroupBy(e => e.TaskId).Select(g => g.OrderByDescending(e => e.Sequence)
            .Select(e => new Decision(e.TaskId, e.EventType, e.DecisionCode)).First()).ToDictionaryAsync(e => e.TaskId, ct);
    }

    // Archive preserves the last terminal decision. A reopen invalidates the previous outcome.
    private static string? Outcome(WorkspaceTaskStatus status, Decision? decision, string? receiptId)
    {
        if (status == WorkspaceTaskStatus.Archived)
            status = decision?.Kind switch
            {
                TaskEventType.TaskClosed => WorkspaceTaskStatus.Closed,
                TaskEventType.TaskCancelled => WorkspaceTaskStatus.Cancelled,
                TaskEventType.TaskCompleted => WorkspaceTaskStatus.Completed,
                _ => status
            };
        return status switch
        {
            WorkspaceTaskStatus.Completed when decision?.Code == TaskConclusionGate.TodoCompleted => "已办结",
            WorkspaceTaskStatus.Completed => receiptId == null && decision?.Code != "stage_archive_passed" ? "历史未核验" : "验收通过",
            WorkspaceTaskStatus.Closed => decision?.Code == "discussion_resolved" ? "讨论已结束" : "已关闭",
            WorkspaceTaskStatus.Cancelled => "已取消",
            WorkspaceTaskStatus.Archived => "已归档",
            _ => null
        };
    }
}
