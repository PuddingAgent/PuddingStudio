using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingScheduling;

namespace PuddingPlatform.Services.Scheduling;

/// <summary>Shared target validation and transactional dispatch for the worker and manual triggers.</summary>
public sealed class WorkspaceScheduleService(
    IOptions<HouseInspectionScheduleOptions> options, PuddingDataPaths paths, TimeProvider clock,
    IWorkspaceAgentCatalog agents, IOutboxCommitSignal signal)
{
    internal const string TaskHandler = "workspace_task";
    internal const string WorkflowHandler = "workspace_workflow";
    internal HouseInspectionSchedule Inspection { get; } = new(options.Value, paths);
    private volatile bool _initialized;

    internal async Task<SqliteScheduleStore> OpenAsync(PlatformDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var connection = db.Database.GetDbConnection();
        if (!_initialized)
        {
            await SqliteScheduleStore.EnsureSchemaAsync(connection, ct, ResolveInspectionOwnersAsync);
            _initialized = true;
        }
        return new SqliteScheduleStore(connection, DispatchAsync);
    }

    internal void NotifyCommitted() => signal.Notify();

    // The host-configured inspection keeps one ID across workspace changes. Only the platform
    // can recover each legacy firing's actual owner from its task, before exposing the history.
    private static async Task ResolveInspectionOwnersAsync(DbTransaction tx, CancellationToken ct)
    {
        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE automation_runs AS r
            SET workspace_id = COALESCE(
                (SELECT workspace_id FROM workspace_tasks WHERE task_id = r.task_id), '')
            WHERE schedule_id = $inspection AND task_id IS NOT NULL;

            UPDATE automation_schedules AS s
            SET (last_run_at_utc, last_fire_time_utc) = (
                SELECT started_at_utc, scheduled_fire_time_utc FROM automation_runs
                WHERE schedule_id = s.id AND workspace_id = s.workspace_id
                ORDER BY started_at_utc DESC, rowid DESC LIMIT 1)
            WHERE id = $inspection;
            """;
        Add(command, "$inspection", HouseInspectionSchedule.Id.ToString("D"));
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record TaskPayload(string? Title, string? Description, string? AcceptanceCriteria, string? Priority,
        string? TaskType, string? PreferredAgentId, string? ExecutionWindow, bool? AutoDispatchEnabled, bool? AllowAgentFallback);
    private sealed record WorkflowPayload(string? GraphId, string? InputJson, string? TitleTemplate);

    private async Task<CreateTaskRequest?> TaskRequestAsync(AutomationScheduleRecord row, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<TaskPayload>(row.PayloadJson!, JsonSerializerOptions.Web);
        if (string.IsNullOrWhiteSpace(payload?.Title)) return null;
        if (payload.PreferredAgentId is { } agent &&
            await agents.FindChatAgentAsync(row.WorkspaceId, agent, ct) is not
                { Identity: { IsResident: true, Enabled: true, Frozen: false } }) return null;
        return new()
        {
            WorkspaceId = row.WorkspaceId, Title = payload.Title.Trim(), Description = payload.Description,
            AcceptanceCriteria = payload.AcceptanceCriteria, TaskType = TaskRoutingMetadata.NormalizeTaskType(payload.TaskType),
            Priority = TaskWireMaps.PriorityFromString(payload.Priority ?? "p3"),
            ExecutionWindow = TaskWireMaps.ExecutionWindowFromString(payload.ExecutionWindow ?? "inherit"),
            PreferredAgentId = payload.PreferredAgentId, AllowAgentFallback = payload.AllowAgentFallback ?? false,
            AutoDispatchEnabled = payload.AutoDispatchEnabled ?? true, Origin = TaskOrigin.AutomationSchedule,
            CreatedBy = row.UpdatedBy ?? row.CreatedBy
        };
    }

    private static WorkflowPayload? Workflow(AutomationScheduleRecord row)
    {
        var payload = JsonSerializer.Deserialize<WorkflowPayload>(row.PayloadJson!, JsonSerializerOptions.Web);
        if (string.IsNullOrWhiteSpace(payload?.GraphId) || payload.GraphId == SqliteTaskPipelineService.SingleGraph)
            return null;
        if (payload.InputJson is { Length: > 0 } input)
        {
            using var json = JsonDocument.Parse(input);
        }
        return payload;
    }

    internal async Task<bool> ValidTargetAsync(AutomationScheduleRecord row, DbConnection connection, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(row.PayloadJson)) return false;
        try
        {
            if (row.Handler == TaskHandler) return await TaskRequestAsync(row, ct) != null;
            if (row.Handler != WorkflowHandler || Workflow(row) is not { } workflow) return false;
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $id";
            Add(command, "$ws", row.WorkspaceId);
            Add(command, "$id", workflow.GraphId!);
            return await command.ExecuteScalarAsync(ct) != null;
        }
        catch (Exception e) when (e is JsonException or TaskStoreException) { return false; }
    }

    private static readonly ScheduleDispatch InvalidTarget =
        new(ScheduleRunStatus.Failed, Error: "执行目标不可用，请检查计划内容和工作区内的智能体或工作流。");

    private async Task<ScheduleDispatch> DispatchAsync(AutomationScheduleRecord row, ScheduleFireKey fire,
        bool ignoreConcurrency, DbTransaction tx, CancellationToken ct)
    {
        await using var check = tx.Connection!.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT 1 FROM Workspaces WHERE WorkspaceId = $ws AND IsEnabled = 1 AND IsFrozen = 0";
        Add(check, "$ws", row.WorkspaceId);
        if (await check.ExecuteScalarAsync(ct) == null)
            return new(ScheduleRunStatus.SkippedWorkspaceUnavailable, Error: "工作区已停用、冻结或不存在。");

        if (!ignoreConcurrency && row.Concurrency == ConcurrencyPolicy.Forbid && await BusyAsync(row, tx, ct))
            return new(ScheduleRunStatus.SkippedConcurrent, Error: "上一次任务或工作流尚未结束。");

        if (string.IsNullOrWhiteSpace(row.PayloadJson)) return InvalidTarget;
        // Invalid targets are audited. I/O errors must escape so the outer transaction rolls back for retry.
        await tx.SaveAsync("schedule_target", ct);
        try
        {
            if (row.Handler == WorkflowHandler)
            {
                if (Workflow(row) is not { } workflow) return InvalidTarget;
                var local = TimeZoneInfo.ConvertTimeFromUtc(fire.FireTimeUtc, TimeZoneInfo.FindSystemTimeZoneById(row.TimeZoneId));
                var run = await SqliteTaskPipelineService.StartScheduledRunAsync(tx, new()
                {
                    WorkspaceId = row.WorkspaceId, GraphId = workflow.GraphId!,
                    Actor = row.UpdatedBy ?? row.CreatedBy ?? "automation",
                    InputPayloadJson = workflow.InputJson,
                    Title = workflow.TitleTemplate?.Replace("{{scheduleName}}", row.Name)
                        .Replace("{{fireTimeLocal}}", local.ToString("yyyy-MM-dd HH:mm"))
                }, ct);
                return run == null ? InvalidTarget : new(ScheduleRunStatus.Dispatched, WorkflowRunId: run);
            }

            var request = row.Handler switch
            {
                HouseInspectionSchedule.Handler => Inspection.CreateRequest(row, fire),
                TaskHandler => await TaskRequestAsync(row, ct),
                _ => null
            };
            if (request == null) return InvalidTarget;
            var task = SqliteWorkspaceTaskStore.PrepareTask(request, clock.GetUtcNow());
            await SqliteWorkspaceTaskStore.WriteCreatedTaskAsync(task, (SqliteTransaction)tx, ct);
            return new(ScheduleRunStatus.Dispatched, TaskId: task.TaskId);
        }
        catch (Exception e) when (e is JsonException or TaskStoreException or ArgumentException or InvalidOperationException)
        {
            await tx.RollbackAsync("schedule_target", ct);
            return InvalidTarget;
        }
        finally
        {
            await tx.ReleaseAsync("schedule_target", ct);
        }
    }

    private static async Task<bool> BusyAsync(AutomationScheduleRecord row, DbTransaction tx, CancellationToken ct)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT task_id, workflow_run_id FROM automation_runs
            WHERE schedule_id = $id AND workspace_id = $ws AND status = $dispatched
            ORDER BY started_at_utc DESC, rowid DESC LIMIT 1
            """;
        Add(cmd, "$id", row.Id.ToString("D"));
        Add(cmd, "$ws", row.WorkspaceId);
        Add(cmd, "$dispatched", (int)ScheduleRunStatus.Dispatched);
        bool task;
        string target;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            task = !reader.IsDBNull(0);
            if (!task && reader.IsDBNull(1)) return false;
            target = reader.GetString(task ? 0 : 1);
        }
        cmd.Parameters.Clear();
        cmd.CommandText = task
            ? "SELECT status FROM workspace_tasks WHERE workspace_id = $ws AND task_id = $target"
            : "SELECT status FROM pipeline_runs WHERE workspace_id = $ws AND run_id = $target";
        Add(cmd, "$ws", row.WorkspaceId);
        Add(cmd, "$target", target);
        if (await cmd.ExecuteScalarAsync(ct) is not long status) return false;
        return task ? !TaskStateMachine.IsTerminal((WorkspaceTaskStatus)status)
            : (TaskPipelineRunStatus)status is not (TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Cancelled or TaskPipelineRunStatus.Failed);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var param = command.CreateParameter();
        param.ParameterName = name;
        param.Value = value;
        command.Parameters.Add(param);
    }
}
