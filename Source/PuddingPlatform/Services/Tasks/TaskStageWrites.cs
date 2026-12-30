using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Task creation and stage commands share the caller's write transaction.</summary>
internal static class TaskStageWrites
{
    internal static async Task<WorkspaceTaskEntity> Card(PlatformDbContext db, string ws, string id, CancellationToken ct) =>
        await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct)
        ?? throw new StageException("stage.task_not_found", 404);

    internal static async Task<DispatchPolicyTemplateDto> Policy(PlatformDbContext db, string ws, string? templateId, CancellationToken ct) =>
        (await Templates(db, ws, ct)).SingleOrDefault(t => t.TemplateId == (templateId ?? StagePolicy.Standard))
            ?? throw new StageException("stage.policy_not_found", 404);

    internal static async Task<VerificationRulePackDto[]> Rules(PlatformDbContext db, WorkspaceTaskEntity task,
        DispatchPolicyStepConfigDto step, string user, CancellationToken ct)
    {
        if (step.StageKey != "verify") return [];
        var ids = Read<string[]>(task.VerificationRulePackIdsJson ?? "[]").Concat(step.RulePackIds).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var packs = await Packs(db, task.WorkspaceId, user, ct);
        return ids.Select(id => packs.SingleOrDefault(p => p.PackId == id && p.IsEnabled)
            ?? throw new StageException("stage.rule_pack_unavailable")).ToArray();
    }

    // Called in the original task transaction, including mixed PATCH requests.
    internal static async Task SyncPolicy(PlatformDbContext db, WorkspaceTaskEntity task, string owner,
        bool initialize, bool packsChanged, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        var template = task.DispatchPolicyTemplateId ?? StagePolicy.Standard;
        var old = await Stages(db, ws, id, ct);
        var init = initialize || old.Any(x => x.TemplateId != template);
        if (old.Any(x => x.Status == "running") && (init || packsChanged))
            throw new StageException("stage.agent_busy", 409);
        if (!init && packsChanged && old.Any(x => x.StageKey == "verify" && x.Status is "passed" or "waiting_human" or "verifying"))
            throw new StageException("stage.version_conflict", 409);
        var policy = await Policy(db, ws, template, ct);
        await Rules(db, task, policy.Steps[3], owner, ct);
        if (init)
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM task_stages WHERE ws={ws} AND task={id}", ct);
            foreach (var step in policy.Steps)
            {
                var stage = new TaskStage(Id(), id, template, step,
                    !step.Enabled ? "skipped" : step.StageKey == "research" ? "ready" : "pending");
                await Save(db, ws, stage, owner, StagePolicy.Checklist(stage.StageKey, await Rules(db, task, step, owner, ct)), ct);
            }
        }
        else if (packsChanged && old.Length > 0)
        {
            var verify = old[3];
            await Save(db, ws, verify with { Version = verify.Version + 1 }, owner,
                StagePolicy.Checklist("verify", await Rules(db, task, verify.Config, owner, ct)), ct);
        }
    }

    internal static async Task SyncPatch(PlatformDbContext db, WorkspaceTaskEntity task, string? actor, bool packsChanged, CancellationToken ct)
    {
        try
        {
            var old = await Stages(db, task.WorkspaceId, task.TaskId, ct);
            await SyncPolicy(db, task, actor ?? task.UpdatedBy ?? task.CreatedBy ?? "",
                old.Length == 0 && task.DispatchPolicyTemplateId != null, packsChanged, ct);
        }
        catch (StageException e)
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, e.Code, task.TaskId);
        }
    }
}
