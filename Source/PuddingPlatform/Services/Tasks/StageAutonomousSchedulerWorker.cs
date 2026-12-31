using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;

namespace PuddingPlatform.Services.Tasks;

public interface IStageExecution
{
    Task<StageRequest> RunAsync(string ws, string user, WorkspaceTaskEntity task, TaskStage[] chain,
        TaskStage stage, string prompt, CancellationToken ct);
}

/// <summary>Single Core owns the database lease. A running row reserves the agent before any model I/O.</summary>
public sealed class StageAutonomousSchedulerWorker(IDbContextFactory<PlatformDbContext> factory,
    TaskStageService service, IStageExecution execution, ILogger<StageAutonomousSchedulerWorker> logger,
    OutboxCommitSignal? signal = null, PuddingCode.Configuration.PuddingDataPaths? paths = null) : BackgroundService
{
    private readonly Dictionary<string, (Task Work, CancellationTokenSource Stop)> jobs = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await ScanAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                { logger.LogWarning(ex, "Stage scheduler scan deferred"); }
                if (signal == null) await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                else
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    wake.CancelAfter(TimeSpan.FromSeconds(5));
                    try { await signal.WaitForStagesAsync(wake.Token); }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                }
            }
        }
        finally
        {
            foreach (var job in jobs.Values) job.Stop.Cancel();
            await Task.WhenAll(jobs.Values.Select(x => x.Work));
            foreach (var job in jobs.Values) job.Stop.Dispose();
        }
    }

    internal async Task ScanAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        foreach (var entry in jobs.Where(x => x.Value.Work.IsCompleted).ToArray())
        {
            jobs.Remove(entry.Key);
            entry.Value.Stop.Dispose();
            if (entry.Value.Work.Exception is { } failure) logger.LogWarning(failure, "Stage settlement failed");
        }
        var cards = await db.WorkspaceTasks.AsNoTracking().Where(TaskTriage.Eligible)
            .Where(t => (t.AutoDispatchEnabled || t.DispatchPolicyTemplateId != null) &&
                (t.Status == WorkspaceTaskStatus.Backlog || t.Status == WorkspaceTaskStatus.Ready) &&
                t.ActiveAssignmentId == null && t.CurrentGateRunId == null &&
                !db.WorkspaceTasks.Any(c => c.WorkspaceId == t.WorkspaceId && c.ParentTaskId == t.TaskId))
            .ToListAsync(ct);
        HashSet<string> live = [];
        foreach (var group in cards.GroupBy(x => x.WorkspaceId))
        {
            var ws = group.Key;
            var limits = await Limits(db, ws, ct);
            var workspace = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws).ToArrayAsync(ct);
            var edges = await TaskDependencyStore.EdgesAsync(db, ws, ct);
            var (_, graph) = await TaskDagReader.AnalyzeAsync(db, ws, workspace, edges, null, ct);
            var ready = graph.ReadyFrontier.ToHashSet();
            foreach (var task in group.Where(t => graph.Positions.ContainsKey(t.TaskId))
                .OrderBy(x => x.Priority).ThenByDescending(x => graph.CriticalPath.Length > 1 && graph.Positions[x.TaskId].OnCriticalPath)
                .ThenBy(x => graph.Positions[x.TaskId].WaveIndex).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.TaskId))
            {
                try
                {
                    var id = task.TaskId;
                    var chain = await Stages(db, ws, id, ct);
                    var stage = chain.FirstOrDefault(s => s.Status is "ready" or "running");
                    if (stage?.RunId is { } active && stage.Status == "running") live.Add(active);
                    if (stage?.Status != "running" && (!limits.Enabled || task.NotBeforeUtc > DateTimeOffset.UtcNow ||
                        task.NextEligibleAtUtc > DateTimeOffset.UtcNow || task.Status == WorkspaceTaskStatus.Backlog &&
                        !limits.AutoResearchBacklogEnabled)) continue;
                    if (chain.Length != 0 && (stage == null || stage.AwaitsHuman)) continue;
                    var user = stage == null ? task.UpdatedBy ?? task.CreatedBy :
                        await db.Database.SqlQuery<string>($"SELECT actor Value FROM task_stages WHERE id={stage.StageId}").SingleAsync(ct);
                    if (user == null) continue;
                    user = await service.OperatorAsync(ws, user, ct);
                    if (await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, user, WorkspaceAccessPolicy.Write, ct) == null) continue;
                    if (chain.Length == 0 || chain[0].TemplateId != task.DispatchPolicyTemplateId)
                    {
                        if (!task.AutoDispatchEnabled || task.DispatchPolicyTemplateId == null && task.Status != WorkspaceTaskStatus.Backlog) continue;
                        await service.BindAsync(ws, id, new(user, true), new() { ExpectedTaskVersion = task.Version,
                            InitializeStages = true, AutoStart = true }, true, ct);
                        chain = await Stages(db, ws, id, ct);
                        stage = chain[0];
                    }
                    if (stage == null) continue;
                    if (stage.Status == "ready")
                    {
                        if (!ready.Contains(id))
                        {
                            var state = graph.Positions[id].DagState;
                            if (state is "waiting_dependency" or "dependency_broken" && stage.WaitingReason != state)
                                await Mark(ws, stage, user, "ready", state, ct);
                            continue;
                        }
                        if (stage.StageKey != "archive" && (await Limits(db, ws, ct)) is { } current &&
                            (!current.Enabled || current.ActiveCounts is { } used && stage.StageKey switch
                            {
                                "research" => used.Research >= current.MaxConcurrentResearch,
                                "plan" => used.Plan >= current.MaxConcurrentPlan,
                                "implement" => used.Implement >= current.MaxConcurrentImplement,
                                "verify" => used.Verify >= current.MaxConcurrentVerify,
                                _ => false
                            }))
                        {
                            if (stage.WaitingReason != "stage_limit") await Mark(ws, stage, user, "ready", "stage_limit", ct);
                            continue;
                        }
                        if (stage.StageKey == "archive") stage = await BeginArchive(ws, id, stage, user, ct);
                        else
                        {
                            if (!task.AutoDispatchEnabled) continue;
                            try
                            {
                                stage = await service.ActAsync(ws, id, stage.StageId, new(user, true), "stage_dispatch",
                                    new() { ExpectedVersion = stage.Version }, ct);
                                if (stage.Status != "running") continue;
                            }
                            catch (StageException e) when (e.Code is "stage.model_tier_forbidden" or "stage.agent_busy" or "stage.write_scope_conflict")
                            {
                                var reason = e.Code switch
                                {
                                    "stage.model_tier_forbidden" => "waiting_for_matching_tier_agent",
                                    "stage.write_scope_conflict" => "write_scope_conflict",
                                    _ => e.Code
                                };
                                if (stage.WaitingReason != reason) await Mark(ws, stage, user, "ready", reason, ct);
                                continue;
                            }
                        }
                    }
                    var key = stage.RunId!;
                    live.Add(key);
                    if (jobs.ContainsKey(key)) continue;
                    var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    jobs.Add(key, (ExecuteStage(ws, user, stage, cancel.Token), cancel));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { logger.LogWarning("Stage admission deferred {TaskId} {Reason}", task.TaskId, ex is StageException e ? e.Code : ex.GetType().Name); }
            }
        }
        foreach (var (key, job) in jobs)
            if (!live.Contains(key)) job.Stop.Cancel();
    }

    private async Task<TaskStage> BeginArchive(string ws, string id, TaskStage stage, string user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chain = await Stages(db, ws, id, ct);
        var task = await TaskStageWrites.Card(db, ws, id, ct);
        if (chain.Length != 6 || chain[5].StageId != stage.StageId || chain[5].Status != "ready" ||
            task.DispatchPolicyTemplateId != stage.TemplateId || chain.Take(5).Any(x => x.Status is not ("passed" or "skipped")))
            throw new StageException("stage.predecessor_not_passed");
        await TaskStageService.RequireDependenciesAsync(db, ws, id, "archive", ct);
        var running = stage with { Status = "running", WaitingReason = null, Version = stage.Version + 1, StartedAtUtc = DateTimeOffset.UtcNow, RunId = Id() };
        await Save(db, ws, running, user, [], ct);
        await Emit(db, ws, id, "task.stage.updated", user, running, ct);
        await tx.CommitAsync(ct);
        return running;
    }

    private async Task ExecuteStage(string ws, string user, TaskStage stage, CancellationToken ct)
    {
        var id = stage.TaskId;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var remaining = stage.StartedAtUtc!.Value.AddSeconds(stage.TimeoutSeconds) - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException();
            timeout.CancelAfter(remaining);
            await using var db = await factory.CreateDbContextAsync(ct);
            var task = await TaskStageWrites.Card(db, ws, id, ct);
            var chain = await Stages(db, ws, id, ct);
            if (!chain.Any(x => x.RunId == stage.RunId && x.Status == "running")) return;
            if (stage.StageKey == "implement" && !TaskWritePlans.HasValidScopes(TaskWritePlans.Read(task.WritePlanJson)))
            {
                await service.PauseUnscopedRunAsync(ws, user, stage, ct);
                return;
            }
            var checks = await Checks(db, stage.StageId, ct);
            var packs = await TaskStageWrites.Rules(db, task, stage.Config, user, ct);
            var comments = await db.TaskComments.Where(c => c.WorkspaceId == ws && c.TaskId == id)
                .OrderByDescending(c => c.Id).Take(20).Select(c => c.Content).ToListAsync(ct);
            var hub = await ProjectContextHub.OpenAsync(db, paths, ws, ct);
            var projectContext = await hub.AssembleAsync(db, id, ct);
            var prompt = Json(new { projectContext, task.Title, task.Description, task.AcceptanceCriteria, task.WritePlanJson,
                stage.StageKey, stage.PromptTemplate, stage.LastRollbackReason, comments, checks,
                rules = packs.Select(p => p.PromptInstructions), prior = chain.Where(x => x.Status == "passed").Select(x => x.Delivery) });
            if (await service.CheckRunningBudgetAsync(ws, stage, user, ct)) return;
            var running = execution.RunAsync(ws, user, task, chain, stage, prompt, timeout.Token);
            try
            {
                while (!running.IsCompleted && await Task.WhenAny(running, Task.Delay(5000, timeout.Token)) != running)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (await service.ShouldPauseAsync(ws, id, timeout.Token))
                    {
                        await timeout.CancelAsync();
                        break;
                    }
                }
            }
            catch
            {
                await timeout.CancelAsync();
                try { await running; } catch (Exception) { /* Preserve the guard failure. */ }
                throw;
            }
            var delivery = await running;
            if (await service.CheckRunningBudgetAsync(ws, stage, user, ct)) return;
            timeout.Token.ThrowIfCancellationRequested();
            if (stage.StageKey == "archive")
            {
                await Mark(ws, stage, user, "passed", null, ct);
                return;
            }
            var reject = stage.StageKey == "verify" && delivery.Decision == "rejected";
            await service.ActAsync(ws, id, stage.StageId, new(stage.AgentId!), reject ? "stage_rollback" : "stage_deliver",
                reject ? new() { TargetStageKey = delivery.TargetStageKey ?? "implement", Reason = delivery.Reason,
                    ExpectedTaskVersion = task.Version, ExpectedVersion = stage.Version } : delivery, ct, stage.RunId);
        }
        catch (CleanStageFailure failure) when (!ct.IsCancellationRequested)
        {
            // A fresh run id lets the next scan own the retry, including after a Core restart.
            try
            {
                if (await service.TryFailoverAsync(ws, user, stage, failure.Message, ct)) return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Stage failover unavailable {StageId} {Error}", stage.StageId, ex.GetType().Name);
            }
            await Mark(ws, stage, user, "blocked", failure.Message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (await service.CheckRunningBudgetAsync(ws, stage, user, ct)) return;
            var reason = ex is StageException e ? e.Code : ex is OperationCanceledException or TimeoutException ? "stage.timeout" : "stage.execution_failed";
            logger.LogWarning("Task {TaskId} stage {Stage} blocked: {Reason} ({ExceptionType})", id, stage.StageKey, reason, ex.GetType().Name);
            await Mark(ws, stage, user, "blocked", reason, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task Mark(string ws, TaskStage stage, string user, string status, string? reason, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await TaskStageWrites.Card(db, ws, stage.TaskId, ct);
        var current = (await Stages(db, ws, stage.TaskId, ct)).SingleOrDefault(x => x.StageId == stage.StageId);
        if (current == null || current.Status != stage.Status || current.RunId != stage.RunId ||
            current.Status == "ready" && current.Version != stage.Version) return;
        if (status == "passed")
        {
            if (stage.StageKey != "archive" || task.Status is not (WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.Backlog)
                || task.ActiveAssignmentId != null || task.CurrentGateRunId != null) return;
            task.Status = WorkspaceTaskStatus.Completed;
            task.CompletedAtUtc = DateTimeOffset.UtcNow;
            task.AutoDispatchEnabled = false;
        }
        var next = current with { Status = status, Version = current.Version + 1, WaitingReason = reason };
        await Save(db, ws, next, user, await Checks(db, stage.StageId, ct), ct);
        task.Version++;
        task.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await Emit(db, ws, task.TaskId, "task.stage.updated", user, next, ct);
        await tx.CommitAsync(ct);
    }
}
