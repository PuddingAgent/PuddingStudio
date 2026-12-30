using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;
using static PuddingPlatform.Services.Tasks.TaskStageWrites;

namespace PuddingPlatform.Services.Tasks;

public sealed partial class TaskStageService
{
    private static StageException Refuse() => new("stage.self_review_forbidden", 403);
    private static StageException Busy() => new("stage.agent_busy", 409);
    private static StageException Order() => new("stage.predecessor_not_passed", 409);
    private const string ScopeRequired = "write_scope_required";

    private static async Task ReopenScopeReview(PlatformDbContext db, string ws, TaskStage[] all, string owner, CancellationToken ct)
    {
        var prior = all[1].Enabled ? all[1] : all[0];
        var review = prior with { Status = "waiting_human", WaitingReason = ScopeRequired, Version = prior.Version + 1 };
        await Save(db, ws, review, owner, await Checks(db, prior.StageId, ct), ct);
    }

    // Already dispatched work can lose its scope before the worker starts or resumes it.
    // Only release the exact run we observed. Restoring scope concurrently wins over this pause.
    internal async Task PauseUnscopedRunAsync(string ws, string user, TaskStage stage, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, stage.TaskId, ct);
        var all = await Stages(db, ws, task.TaskId, ct);
        if (all.Length != 6 || all[2].Status != "running" || all[2].RunId != stage.RunId ||
            TaskWritePlans.HasValidScopes(TaskWritePlans.Read(task.WritePlanJson))) return;
        Writable(task);
        await PauseImplementation(db, task, all, user, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<TaskStage> PauseImplementation(PlatformDbContext db, WorkspaceTaskEntity task,
        TaskStage[] all, string owner, CancellationToken ct)
    {
        var current = all[2];
        var pending = new TaskStage(current.StageId, task.TaskId, current.TemplateId, current.Config, "pending",
            current.Round, current.Version + 1, LastRollbackReason: current.LastRollbackReason);
        await ReopenScopeReview(db, task.WorkspaceId, all, owner, ct);
        await Save(db, task.WorkspaceId, pending, owner, StagePolicy.Checklist("implement", []), ct);
        await Touch(db, task, owner, "task.stage.updated", new { stage = pending, reason = ScopeRequired }, ct);
        return pending;
    }

    // A decision may have been redirected since the stage ran. Check both grants under
    // the decision's write lock, without rewriting ownership of the delivered stage.
    private static async Task<string> DecisionOwner(PlatformDbContext db, string ws, string owner,
        StageActor actor, CancellationToken ct)
    {
        var writers = await WorkspaceAccessQuery.Users(db, ws, WorkspaceAccessPolicy.Write)
            .Where(u => u.UserId == owner || u.UserId == actor.Id).Select(u => u.UserId).ToListAsync(ct);
        if (!writers.Contains(actor.Id)) throw new StageException("stage.operator_unavailable", 403);
        return writers.Contains(owner) ? owner : actor.Id;
    }

    // Recheck inside the write transaction. A scan, manual dispatch or CLI request may race an edge edit.
    internal static async Task RequireDependenciesAsync(PlatformDbContext db, string ws, string id, string key, CancellationToken ct)
    {
        var gate = await TaskDependencyStore.EvaluateInContextAsync(db, ws, id, ct)
            ?? throw new StageException("stage.task_not_found", 404);
        var early = gate.State == TaskDependencyEvaluationState.Waiting && key == "research" &&
            !await db.TaskDependencies.AnyAsync(d => d.WorkspaceId == ws && d.SuccessorTaskId == id &&
                gate.WaitingOnTaskIds.Contains(d.PredecessorTaskId) && !d.AllowEarlyResearch, ct);
        if (!TaskDagAnalyzer.CanStart(key, gate.State, early))
            throw new StageException(gate.State == TaskDependencyEvaluationState.Broken
                ? "stage.dependency_broken" : "stage.waiting_dependency", 409);
    }

    private async Task<TaskStage> Allocate(PlatformDbContext db, WorkspaceTaskEntity task, TaskStage stage,
        FleetAgentStatus[] pool, string? requested, string? author, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var limits = await Limits(db, ws, ct);
        var counts = limits.ActiveCounts!;
        if (stage.StageKey switch
        {
            "research" => counts.Research >= limits.MaxConcurrentResearch,
            "plan" => counts.Plan >= limits.MaxConcurrentPlan,
            "implement" => counts.Implement >= limits.MaxConcurrentImplement,
            "verify" => counts.Verify >= limits.MaxConcurrentVerify,
            _ => true
        }) throw Busy();
        var running = await Rows<TaskStage>(db, $"SELECT body Value FROM task_stages WHERE ws={ws} AND state='running'", ct);
        if (await TaskDispatchAdmission.OverlapsAsync(db, task, null, ct))
            throw new StageException("stage.write_scope_conflict", 409);
        var plan = TaskWritePlans.Read(task.WritePlanJson);
        foreach (var peer in running)
        {
            var other = TaskWritePlans.Read((await Card(db, ws, peer.TaskId, ct)).WritePlanJson);
            var bothWriting = stage.StageKey == "implement" && peer.StageKey == "implement";
            if (plan?.WriteScopes is not { Length: > 0 } || other?.WriteScopes is not { Length: > 0 })
            {
                if (bothWriting) throw new StageException("stage.write_scope_conflict", 409);
                continue;
            }
            if (TaskWritePlans.Compare(plan, other, peer.TaskId, "") != null)
                throw new StageException("stage.write_scope_conflict", 409);
        }
        if (stage.StageKey == "verify" && requested != null && Same(requested, author)) throw Refuse();
        return await router.SelectAsync(db, task, stage, pool, requested, author, false, ct);
    }

    private static void Reserve(PlatformDbContext db, string ws, TaskStage stage)
    {
        db.AgentExecutionReservations.Add(new()
        {
            ReservationId = stage.RunId!, WorkspaceId = ws, TaskId = stage.TaskId, AgentId = stage.AgentId!,
            OwnerId = "stage:" + stage.StageId, LeaseUntilUtc = stage.StartedAtUtc!.Value.AddSeconds(stage.TimeoutSeconds),
            CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    private async Task<TaskStage?> CheckBudgetAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        TaskStage stage, string user, CancellationToken ct)
    {
        if (costs == null || !costs.Enabled(task.WorkspaceId)) return null;
        var now = DateTimeOffset.UtcNow;
        var decision = await costs.CheckAsync(db, task, now, ct);
        if (decision == null) return null;
        if (!decision.Pause)
        {
            await costs.WarnAsync(db, task, decision, now, ct);
            return null;
        }
        var pending = new TaskStage(stage.StageId, task.TaskId, stage.TemplateId, stage.Config, "ready",
            stage.Round, stage.Version + 1, WaitingReason: TaskCostGuard.Blocker);
        task.Status = WorkspaceTaskStatus.Blocked;
        task.AutoDispatchEnabled = false;
        task.BlockerKind = TaskCostGuard.Blocker;
        task.BlockerReason = decision.Message;
        await Save(db, task.WorkspaceId, pending, user, await Checks(db, stage.StageId, ct), ct);
        await Touch(db, task, user, TaskCostGuard.Blocker, new { stage, decision.Message }, ct);
        return pending;
    }

    public async Task<bool> ShouldPauseAsync(string ws, string taskId, CancellationToken ct)
    {
        if (costs == null || !costs.Enabled(ws)) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await Card(db, ws, taskId, ct);
        return await costs.CheckAsync(db, task, DateTimeOffset.UtcNow, ct) is { Pause: true };
    }

    internal async Task<bool> CheckRunningBudgetAsync(string ws, TaskStage stage, string user, CancellationToken ct)
    {
        if (costs == null || !costs.Enabled(ws)) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, stage.TaskId, ct);
        var current = (await Stages(db, ws, stage.TaskId, ct)).SingleOrDefault(s => s.StageId == stage.StageId);
        if (current?.Status != "running" || current.RunId != stage.RunId) return true;
        var paused = await CheckBudgetAsync(db, task, current, user, ct) != null;
        await tx.CommitAsync(ct);
        return paused;
    }

    internal async Task<bool> TryFailoverAsync(string ws, string user, TaskStage failed, string reason, CancellationToken ct)
    {
        if (!new StageInfrastructureException(reason).Retryable || failed.MemberId == null) return false;
        router.Cool(failed, reason);
        if (failed.Round >= failed.MaxRounds) return false;
        var candidates = await pool.CandidatesAsync(ws, failed.TaskId, user, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, failed.TaskId, ct);
        Writable(task);
        var all = await Stages(db, ws, failed.TaskId, ct);
        var current = all.SingleOrDefault(x => x.StageId == failed.StageId);
        if (current?.Status != "running" || current.RunId != failed.RunId || current.Version != failed.Version ||
            task.ActiveAssignmentId != null) return false;
        if (current.StageKey == "implement" && !TaskWritePlans.HasValidScopes(TaskWritePlans.Read(task.WritePlanJson)))
        {
            await PauseImplementation(db, task, all, user, ct);
            await tx.CommitAsync(ct);
            return true;
        }
        await RequireDependenciesAsync(db, ws, task.TaskId, current.StageKey, ct);
        if (await CheckBudgetAsync(db, task, current, user, ct) != null)
        {
            await tx.CommitAsync(ct);
            return true;
        }
        if (!await ReleaseRunAsync(db, ws, current, reason, ct)) return false;
        var next = await router.SelectAsync(db, task, current, candidates, null, all[2].AgentId, true, ct);
        next = next with { Round = current.Round + 1, Version = current.Version + 1 };
        await db.SaveChangesAsync(ct);
        Reserve(db, ws, next);
        await Save(db, ws, next, user, await Checks(db, current.StageId, ct), ct);
        await Touch(db, task, user, "stage.model_failover", new
        {
            next.RunId, current.StageId, current.StageKey, current.PoolId, fromSourceKind = current.SourceKind,
            fromProviderId = current.ProviderId, fromModelId = current.ModelId, reasonCode = reason,
            toSourceKind = next.SourceKind, toProviderId = next.ProviderId, toModelId = next.ModelId,
            occurredAtUtc = DateTimeOffset.UtcNow
        }, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool MissingEvidence(StageChecklistItemDto item, string? author) =>
        item.Required && (!item.Checked || string.IsNullOrWhiteSpace(item.Evidence) ||
            author != null && Same(author, item.CheckedBy));

    private static void ApplyChecks(StageChecklistItemDto[] checks, StageCheckInput[]? input, string who)
    {
        foreach (var change in input ?? [])
        {
            var index = Array.FindIndex(checks, c => c.ItemId == change.ItemId);
            if (index < 0) throw new StageException("stage.checklist_incomplete");
            checks[index] = checks[index] with { Checked = change.Checked, Evidence = change.Evidence?.Trim(),
                CheckedBy = who, CheckedAtUtc = DateTimeOffset.UtcNow };
        }
    }

    public async Task<TaskStage> ActAsync(string ws, string id, string stageId, StageActor actor, string action,
        StageRequest input, CancellationToken ct, string? runId = null)
    {
        var account = action == "stage_dispatch" ? await OperatorAsync(ws, actor.Id, ct) : actor.Id;
        var candidates = action == "stage_dispatch" ? await pool.CandidatesAsync(ws, id, account, ct) : [];
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, id, ct);
        Writable(task);
        if (input.ExpectedTaskVersion.HasValue || action == "stage_rollback") Version(input.ExpectedTaskVersion, task.Version);
        var all = await Stages(db, ws, id, ct);
        int i = Array.FindIndex(all, s => s.StageId == stageId);
        if (i < 0 || all.Length != 6 || all[i].TemplateId != task.DispatchPolicyTemplateId) throw Order();
        var stage = all[i];
        if (input.ExpectedVersion.HasValue || action is "stage_decide" or "edit") Version(input.ExpectedVersion, stage.Version);
        if (runId != null && stage.RunId != runId) throw new StageException("stage.version_conflict", 409);
        if (action != "edit" && (all.Take(i).Any(x => x.Status is not ("passed" or "skipped")) ||
            stage.Status is "passed" or "skipped" or "pending")) throw Order();
        var author = all[2].AgentId;
        var human = stage.RequireHumanApproval || stage.GateMode is "human_checkpoint" or "auto_then_human";
        if ((i == 3 || i == 4 && action == "stage_decide") && Same(actor.Id, author)) throw Refuse();
        if (!actor.Human && (i == 4 || action == "stage_decide" && (stage.AwaitsHuman || human || stage.GateMode != "agent_review")))
            throw Refuse();
        if (!actor.Human && action is "stage_deliver" or "stage_update_checklist" or "stage_rollback" &&
            !Same(actor.Id, stage.AgentId)) throw Refuse();
        if (i == 5 && !(action == "edit" && stage.Status == "blocked") &&
            (action != "stage_rollback" || stage.Status == "running")) throw Order();

        var checks = await Checks(db, stageId, ct);
        var before = stage;
        string evt = "task.stage.updated";
        var owner = await db.Database.SqlQuery<string>($"SELECT actor Value FROM task_stages WHERE id={stageId}").SingleAsync(ct);
        var continuationOwner = actor.Human && action is ("stage_decide" or "stage_rollback" or "stage_deliver")
            ? await DecisionOwner(db, ws, owner, actor, ct) : owner;
        var beforeImplementation = all[2].Enabled && i == (all[1].Enabled ? 1 : 0);
        bool MissingScope() => !TaskWritePlans.HasValidScopes(TaskWritePlans.Read(task.WritePlanJson));
        var rules = await Rules(db, task, stage.Config, owner, ct);
        if (i == 3 && action != "stage_rollback")
        {
            var expected = StagePolicy.Checklist("verify", rules);
            checks = expected.Select(c => checks.FirstOrDefault(x => c.ItemId == x.ItemId &&
                c.Title == x.Title && c.Required == x.Required) ?? c).ToArray();
        }
        switch (action)
        {
            case "edit":
                if (!actor.Human || stage.Status is not ("ready" or "pending" or "blocked")) throw Order();
                var config = stage.Config with
                {
                    Title = input.Title ?? stage.Title, PromptTemplate = input.PromptTemplate ?? input.Goal ?? stage.PromptTemplate,
                    PreferredAgentIds = input.PreferredAgentIds ?? stage.PreferredAgentIds, AllowedPoolIds = input.AllowedPoolIds ?? stage.AllowedPoolIds,
                    AgentAcquisitionMode = input.AgentAcquisitionMode ?? stage.AgentAcquisitionMode,
                    ExcludedModelPatterns = input.ExcludedModelPatterns ?? stage.ExcludedModelPatterns,
                    GateMode = input.GateMode ?? (input.RequireHumanApproval switch { true => "human_checkpoint", false => "auto_gate", _ => stage.GateMode }),
                    RequireHumanApproval = input.RequireHumanApproval ?? stage.RequireHumanApproval,
                    RulePackIds = input.RulePackIds ?? stage.RulePackIds, TimeoutSeconds = input.TimeoutSeconds ?? stage.TimeoutSeconds,
                    MaxRounds = input.MaxRounds ?? stage.MaxRounds
                };
                StagePolicy.Validate(all.Select(x => x.StageId == stageId ? config : x.Config).ToArray());
                owner = actor.Id;
                checks = StagePolicy.Checklist(stage.StageKey, await Rules(db, task, config, owner, ct));
                stage = stage with { Config = config, Status = stage.Status == "blocked" ? "ready" : stage.Status };
                break;
            case "stage_dispatch":
                if (stage.Status != "ready" || i > 3 || task.ActiveAssignmentId != null ||
                    await db.WorkspaceTasks.AnyAsync(c => c.WorkspaceId == ws && c.ParentTaskId == id, ct)) throw Order();
                if (i == 2 && MissingScope())
                {
                    var pending = await PauseImplementation(db, task, all, account, ct);
                    await tx.CommitAsync(ct);
                    return pending;
                }
                await RequireDependenciesAsync(db, ws, id, stage.StageKey, ct);
                if (await CheckBudgetAsync(db, task, stage, account, ct) is { } paused)
                {
                    await tx.CommitAsync(ct);
                    return paused;
                }
                if (task.BlockerKind == TaskCostGuard.Blocker)
                {
                    task.Status = WorkspaceTaskStatus.Ready;
                    task.BlockerKind = task.BlockerReason = null;
                }
                stage = await Allocate(db, task, stage, candidates, input.AgentId, author, ct);
                owner = account;
                if (await db.AgentExecutionReservations.AnyAsync(r => r.WorkspaceId == ws && r.Status == "active" &&
                    (r.TaskId == id || r.AgentId == stage.AgentId), ct)) throw Busy();
                Reserve(db, ws, stage);
                if (task.Status == WorkspaceTaskStatus.Backlog && TaskStateMachine.CanTransition(task.Status, WorkspaceTaskStatus.Ready))
                    task.Status = WorkspaceTaskStatus.Ready;
                break;
            case "stage_update_checklist":
                if (stage.Status != "running") throw Order();
                ApplyChecks(checks, input.Items, actor.Id);
                evt = "task.stage.checklist_updated";
                break;
            case "stage_deliver":
                if (stage.Status != "running" || i > 3) throw Order();
                if (i == 3 && Same(stage.AgentId, author)) throw Refuse();
                ApplyChecks(checks, input.Items, actor.Id);
                var missing = checks.Where(c => MissingEvidence(c, i == 3 ? author : null)).ToArray();
                if (missing.Length != 0)
                {
                    // Only the scheduler's run-bound final review is a failed verdict. Interactive
                    // submissions remain editable and return 400 without consuming a round.
                    if (i == 3 && runId != null)
                        return await Rollback(2, true, "验收缺少必要证据：" + string.Join("、", missing.Select(c => c.Code)));
                    throw new StageException("stage.checklist_incomplete");
                }
                if (i == 2 && (string.IsNullOrWhiteSpace(input.Branch) || input.HeadCommit is not { Length: >= 7 and <= 64 } sha ||
                    !sha.All(char.IsAsciiHexDigit) || string.IsNullOrWhiteSpace(input.ChangedFilesSummary) ||
                    input.ExecutedChecks is not { Length: > 0 } || input.ExecutedChecks.Any(string.IsNullOrWhiteSpace)))
                    throw new StageException("stage.evidence_incomplete");
                var needsScope = beforeImplementation && MissingScope();
                stage = stage with { Status = human || needsScope ? "waiting_human" :
                    stage.GateMode is "agent_review" or "auto_then_agent" ? "verifying" : "passed",
                    WaitingReason = needsScope ? ScopeRequired : null,
                    DeliveryId = Id(), Delivery = input };
                evt = "task.stage.delivered";
                break;
            case "stage_decide":
                if (Same(stage.AgentId, actor.Id)) throw Refuse();
                if (!stage.AwaitsHuman && stage.Status != "verifying" ||
                    input.DeliveryId != null && input.DeliveryId != stage.DeliveryId) throw Order();
                if (input.Decision == "rejected")
                    return await Rollback(i is 3 or 4 && all[2].Enabled ? 2 : i, true, input.Reason);
                if (input.Decision != "passed") throw new StageException("stage.invalid_decision");
                if (checks.Any(c => MissingEvidence(c, i == 3 ? author : null)))
                    throw new StageException("stage.checklist_incomplete");
                if (beforeImplementation && MissingScope())
                {
                    if (stage.AwaitsHuman) throw new StageException("stage.write_scope_required", 409);
                    stage = stage with { Status = "waiting_human", WaitingReason = ScopeRequired };
                    break;
                }
                if (stage.WaitingReason == ScopeRequired) Version(input.ExpectedTaskVersion, task.Version);
                stage = stage with { Status = "passed", WaitingReason = null };
                evt = "task.stage.verdict";
                break;
            case "stage_rollback":
                var target = Array.FindIndex(all, x => x.StageKey == input.TargetStageKey);
                if (target < 0 || target > i || target == 5) throw new StageException("stage.rollback_invalid_target");
                if (target != i) Version(input.ExpectedVersion, stage.Version);
                return await Rollback(target, false, input.Reason);
            default: throw new StageException("stage.invalid_action");
        }

        stage = stage with { Version = stage.Version + 1 };
        await Save(db, ws, stage, owner, checks, ct);
        if (stage.Status == "passed")
        {
            var next = all.Skip(i + 1).First(x => x.Enabled);
            if (actor.Human && action == "stage_decide" && next.StageKey == "archive") continuationOwner = actor.Id;
            var nextChecks = StagePolicy.Checklist(next.StageKey, await Rules(db, task, next.Config, continuationOwner, ct));
            await Save(db, ws, next with { Status = next.StageKey == "approve" ? "waiting_human" : "ready",
                Version = next.Version + 1 }, continuationOwner, nextChecks, ct);
        }
        await Touch(db, task, actor.Id, evt, new { stage, checks, input.Reason, input.Decision }, ct);
        await tx.CommitAsync(ct);
        return stage;

        async Task<TaskStage> Rollback(int target, bool rejection, string? reason)
        {
            if (!all[target].Enabled || string.IsNullOrWhiteSpace(reason))
                throw new StageException("stage.rollback_invalid_target");
            var prior = all[target];
            var blocked = (rejection || !actor.Human) && prior.Round >= prior.MaxRounds;
            var needsScope = target == 2 && !blocked && MissingScope();
            if (needsScope) await ReopenScopeReview(db, ws, all, continuationOwner, ct);
            var status = blocked ? "blocked" : needsScope ? "pending" : "ready";
            for (var n = target; n <= i; n++)
            {
                var old = all[n];
                if (!old.Enabled) continue;
                all[n] = new(old.StageId, id, old.TemplateId, old.Config, n == target ? status : "pending",
                    old.Round + (n == target ? 1 : 0), old.Version + 1, LastRollbackReason: reason);
                var checklist = StagePolicy.Checklist(old.StageKey, await Rules(db, task, old.Config, continuationOwner, ct));
                await Save(db, ws, all[n], continuationOwner, checklist, ct);
            }
            await Touch(db, task, actor.Id, "task.stage.rolled_back",
                new { rejected = before with { Status = "rejected" }, owner, checks, reason, targetStageKey = prior.StageKey, round = all[target].Round }, ct);
            await tx.CommitAsync(ct);
            return all[target];
        }
    }
}
