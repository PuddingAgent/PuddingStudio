using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;

namespace PuddingPlatform.Services.Tasks;

public sealed partial class TaskStageService
{
    private static StageException Refuse() => new("stage.self_review_forbidden", 403);
    private static StageException Busy() => new("stage.agent_busy", 409);
    private static StageException Order() => new("stage.predecessor_not_passed", 409);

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

    private static async Task<FleetAgentStatus> Allocate(PlatformDbContext db, WorkspaceTaskEntity task, TaskStage stage,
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
        var slots = await Slots(db, ws, task.TaskId, ct);
        var preferences = stage.PreferredAgentIds.Concat(slots.Where(s => s.Role == stage.StageKey).Select(s => s.AgentId))
            .Append(task.PreferredAgentId).ToList();
        var eligible = pool.Where(a => (requested == null || a.AgentId == requested) &&
            (a.BoundTaskId == null || a.BoundTaskId == task.TaskId)).ToArray();
        if (stage.StageKey == "verify" && requested != null && Same(requested, author)) throw Refuse();
        var matches = eligible.Where(a => StagePolicy.Matches(stage.Config, a) &&
            (stage.StageKey != "verify" || !Same(a.AgentId, author))).ToArray();
        if (matches.Length == 0) throw new StageException("stage.model_tier_forbidden");
        return matches.Where(a => a.Online && a.Status == "idle" && !running.Any(s => Same(s.AgentId, a.AgentId)))
            .OrderBy(a => preferences.IndexOf(a.AgentId) is var pos && pos >= 0 ? pos : int.MaxValue)
            .ThenBy(a => a.AgentId).FirstOrDefault() ?? throw Busy();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Complete(StageChecklistItemDto[] items, string? author)
    {
        if (items.Any(i => i.Required && (!i.Checked || string.IsNullOrWhiteSpace(i.Evidence) ||
            author != null && Same(author, i.CheckedBy)))) throw new StageException("stage.checklist_incomplete");
    }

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
        if (!actor.Human && (i == 4 || action == "stage_decide" && (human || stage.GateMode != "agent_review")))
            throw Refuse();
        if (!actor.Human && action is "stage_deliver" or "stage_update_checklist" or "stage_rollback" &&
            !Same(actor.Id, stage.AgentId)) throw Refuse();
        if (i == 5 && !(action == "edit" && stage.Status == "blocked") &&
            (action != "stage_rollback" || stage.Status == "running")) throw Order();

        var checks = await Checks(db, stageId, ct);
        var before = stage;
        string evt = "task.stage.updated";
        var owner = await db.Database.SqlQuery<string>($"SELECT actor Value FROM task_stages WHERE id={stageId}").SingleAsync(ct);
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
                    PreferredAgentIds = input.PreferredAgentIds ?? stage.PreferredAgentIds, AllowedTiers = input.AllowedTiers ?? stage.AllowedTiers,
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
                await RequireDependenciesAsync(db, ws, id, stage.StageKey, ct);
                var agent = await Allocate(db, task, stage, candidates, input.AgentId, author, ct);
                owner = account;
                stage = stage with { AgentId = agent.AgentId, ModelId = agent.ModelId, Status = "running",
                    RunId = Id(), StartedAtUtc = DateTimeOffset.UtcNow, WaitingReason = null };
                if (await db.AgentExecutionReservations.AnyAsync(r => r.WorkspaceId == ws && r.Status == "active" &&
                    (r.TaskId == id || r.AgentId == agent.AgentId), ct)) throw Busy();
                db.AgentExecutionReservations.Add(new()
                {
                    ReservationId = stage.RunId!, WorkspaceId = ws, TaskId = id, AgentId = agent.AgentId, OwnerId = "stage:" + stageId,
                    LeaseUntilUtc = stage.StartedAtUtc!.Value.AddSeconds(stage.TimeoutSeconds), CreatedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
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
                Complete(checks, i == 3 ? author : null);
                if (i == 2 && (string.IsNullOrWhiteSpace(input.Branch) || input.HeadCommit is not { Length: >= 7 and <= 64 } sha ||
                    !sha.All(char.IsAsciiHexDigit) || string.IsNullOrWhiteSpace(input.ChangedFilesSummary) ||
                    input.ExecutedChecks is not { Length: > 0 } || input.ExecutedChecks.Any(string.IsNullOrWhiteSpace)))
                    throw new StageException("stage.evidence_incomplete");
                stage = stage with { Status = human ? "waiting_human" :
                    stage.GateMode is "agent_review" or "auto_then_agent" ? "verifying" : "passed",
                    DeliveryId = Id(), Delivery = input };
                evt = "task.stage.delivered";
                break;
            case "stage_decide":
                if (Same(stage.AgentId, actor.Id)) throw Refuse();
                if (!stage.AwaitsHuman && stage.Status != "verifying" ||
                    input.DeliveryId != null && input.DeliveryId != stage.DeliveryId) throw Order();
                if (input.Decision == "rejected")
                    return await Rollback(i is 3 or 4 && all[2].Enabled ? 2 : i, true);
                if (input.Decision != "passed") throw new StageException("stage.invalid_decision");
                Complete(checks, i == 3 ? author : null);
                stage = stage with { Status = "passed" };
                evt = "task.stage.verdict";
                break;
            case "stage_rollback":
                var target = Array.FindIndex(all, x => x.StageKey == input.TargetStageKey);
                if (target < 0 || target >= i || !all[target].Enabled) throw new StageException("stage.rollback_invalid_target");
                return await Rollback(target, false);
            default: throw new StageException("stage.invalid_action");
        }

        stage = stage with { Version = stage.Version + 1 };
        await Save(db, ws, stage, owner, checks, ct);
        if (stage.Status == "passed")
        {
            var next = all.Skip(i + 1).First(x => x.Enabled);
            if (actor.Human && action == "stage_decide" && next.StageKey == "archive") owner = actor.Id;
            var nextChecks = StagePolicy.Checklist(next.StageKey, await Rules(db, task, next.Config, owner, ct));
            await Save(db, ws, next with { Status = next.StageKey == "approve" ? "waiting_human" : "ready",
                Version = next.Version + 1 }, owner, nextChecks, ct);
        }
        await Touch(db, task, actor.Id, evt, new { stage, checks, input.Reason, input.Decision }, ct);
        await tx.CommitAsync(ct);
        return stage;

        async Task<TaskStage> Rollback(int target, bool rejection)
        {
            if (target >= all.Length || !all[target].Enabled || string.IsNullOrWhiteSpace(input.Reason))
                throw new StageException("stage.rollback_invalid_target");
            var prior = all[target];
            var blocked = (rejection || runId != null) && prior.Round >= prior.MaxRounds;
            for (var n = target; n <= i; n++)
            {
                var old = all[n];
                if (!old.Enabled) continue;
                all[n] = new(old.StageId, id, old.TemplateId, old.Config, n == target ? blocked ? "blocked" : "ready" : "pending",
                    old.Round + (n == target ? 1 : 0), old.Version + 1, LastRollbackReason: input.Reason);
                await Save(db, ws, all[n], owner, StagePolicy.Checklist(old.StageKey, await Rules(db, task, old.Config, owner, ct)), ct);
            }
            await Touch(db, task, actor.Id, "task.stage.rolled_back",
                new { rejected = before with { Status = "rejected" }, checks, input.Reason, targetStageKey = prior.StageKey, round = all[target].Round }, ct);
            await tx.CommitAsync(ct);
            return all[target];
        }
    }
}
