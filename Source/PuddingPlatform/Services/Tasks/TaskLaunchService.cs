using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingChatScope;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskLaunchResult(WorkspaceTask Task, string AgentId, string SessionId,
    string AssignmentId, string DispatchStatus);

/// <summary>先准备负责人和独立会话，再以正式指派事务作为派发提交点。</summary>
public sealed class TaskLaunchService(SqliteWorkspaceTaskStore store, TaskCommandService commands,
    ITaskChecklistStore checklists, ITaskCrewAgentService crew, IScopedChatSessionService chats,
    TaskDispatchProcessor dispatcher, IDbContextFactory<PlatformDbContext> factory, ILogger<TaskLaunchService> logger)
{
    public async Task<TaskLaunchResult> LaunchAsync(CreateTaskRequest request, string actor,
        IReadOnlyList<string>? checklistItems, CancellationToken ct)
    {
        var ws = request.WorkspaceId;
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(actor))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请登录并填写单据标题。");
        if (checklistItems?.Any(item => string.IsNullOrWhiteSpace(item) ||
                item.Trim().Length > TaskChecklistRules.MaxTitleLength) == true)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                $"验收条目不能为空，且每条最多 {TaskChecklistRules.MaxTitleLength} 个字符。");

        // 禁止通用调度器在准备会话期间抢占这张卡。
        var task = await store.CreateTaskAsync(request with
        {
            Title = request.Title.Trim(), Origin = TaskOrigin.Manual, CreatedBy = actor, UpdatedBy = actor,
            PreferredAgentId = null, AutoDispatchEnabled = false, AllowAgentFallback = false
        }, ct);
        var id = task.TaskId;
        var principal = new CrewPrincipal(ws, TaskInstructionEnvelope.FromSystemId, actor);
        string agentId;
        string sessionId;
        try
        {
            if (checklistItems is { Count: > 0 })
                foreach (var title in checklistItems.Select(t => t.Trim()).Distinct(StringComparer.Ordinal))
                    await checklists.CreateAsync(ws, id, title, ct: ct);
            var items = await checklists.SeedDefaultsAsync(ws, id, ct);
            task = await commands.PatchAsync(ws, id, task.Version, null, null, null, null, null,
                null, null, null, null, status: WorkspaceTaskStatus.Ready, updatedBy: actor, ct: ct);

            var result = await crew.SpawnAsync(principal, id, $"launch-{id}", [new CrewWorker
            {
                Name = $"负责人 · {task.Title}", RoleTag = "owner", TemplateId = "general-assistant",
                WriteScopes = task.WritePlan?.WriteScopes
            }], ct);
            agentId = result.Spawned.Single().AgentId;
            var key = new ScopedSessionKey(ws, actor, SessionScope.TaskBound, agentId, id);
            var binding = await chats.EnsureSessionAsync(key, ct: ct);
            if (binding is not { Scope: SessionScope.TaskBound, ReadOnly: false } || binding.SessionId != key.TaskSessionId())
                throw new TaskStoreException(TaskErrorCode.AgentUnavailable, "无法打开负责人会话，请检查工作区写入权限。", id);
            sessionId = binding.SessionId;

            var instruction = task.WorkItemKind switch
            {
                WorkItemKind.Requirement => "先将需求细化为可验证的验收清单，梳理依赖和拆分建议。",
                WorkItemKind.Issue => "先排查问题，给出根因、证据和处理建议。",
                WorkItemKind.Defect => "先复现缺陷并补充回归测试，再修复和验证。",
                _ => "核对验收标准，推进任务并提交可核验的交付物。"
            };
            instruction += "\n验收清单：\n" + string.Join('\n', items.Select(item => "- " + item.Title));
            task = await commands.ApplyCommandAsync(ws, id, TaskCommand.Assign, task.Version, agentId,
                updatedBy: actor, ct: ct, launchInstruction: instruction);
        }
        catch (Exception ex)
        {
            // 写入确认可能随请求取消丢失。只撤销本次仍持有版本的未派发卡，不能停掉已提交的指派。
            await CancelPreparationAsync(principal, task);
            if (ex is CrewException)
                throw new TaskStoreException(TaskErrorCode.AgentUnavailable, "无法创建负责人，请检查通用助手模板是否启用。", id);
            throw;
        }

        // 提交后由持久化发件箱持有任务。同步尝试只取这一条，缓派和失败交由后台扫描恢复。
        var assignment = task.ActiveAssignmentId!;
        try { await dispatcher.ProcessAsync(assignment, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Task {TaskId} initial dispatch deferred to outbox recovery", id);
        }
        await using var db = await factory.CreateDbContextAsync(ct);
        var status = await db.TaskDispatchOutbox.AsNoTracking().Where(o => o.WorkspaceId == ws &&
            o.TaskId == id && o.AssignmentId == assignment).Select(o => o.Status).SingleAsync(ct);
        return new((await store.GetTaskAsync(ws, id, ct))!, agentId, sessionId, assignment, status);
    }

    private async Task CancelPreparationAsync(CrewPrincipal principal, WorkspaceTask task)
    {
        try
        {
            var current = await store.GetTaskAsync(task.WorkspaceId, task.TaskId, CancellationToken.None);
            if (current == null || current.ActiveAssignmentId != null || current.Version != task.Version) return;
            await commands.ApplyCommandAsync(task.WorkspaceId, task.TaskId, TaskCommand.Cancel, task.Version,
                updatedBy: principal.ActorId);
            await crew.ReclaimAsync(principal, task.TaskId, null, "启动准备失败", false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not cancel preparation of task {TaskId}", task.TaskId);
        }
    }
}
