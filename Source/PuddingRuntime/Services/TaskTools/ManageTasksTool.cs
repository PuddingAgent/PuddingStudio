using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.TaskTools;

/// <summary>
/// manage_tasks — 管理者视角任务看板交互（跨 Agent 的完整 CRUD + 命令操作）。
/// <para>与执行者视角的 task_list/task_get/task_claim/task_update 互补，无 mine 范围限制。</para>
/// </summary>
[Tool(
    id: "manage_tasks",
    name: "管理工作区任务",
    description: "常驻智能体可管理工作区看板，无需开启智能体管理开关。【讨论】comments 读取任务讨论，comment 用 content 公开答复，可传 reply_to、deliverable 和 document_name，勿泄露私人聊天。【消息委派】grant_peer_access / revoke_peer_access 用 task_id 和 agent_id 登记或撤销查卡与留言权限，不指派、不改状态。【何时用】创建任务、查看整个看板、分配任务给 Agent 或管理执行状态。【怎么用】action 指定操作：list/create/get/read_image/comments/comment/grant_peer_access/revoke_peer_access/update/delete/assign/run_now/submit_verification/accept/stop_execution/close/cancel/reopen/archive/mark_failed/resume/requeue/convert/batch_update/bulk_cancel。workspace_id 由运行时注入。submit_verification 需 task_id 和 expected_version，提交本卡最新正式交付物，返回 gate_run_id，仍待验收。已有验收凭据的交付用 accept 签收，需 expected_version 和 expected_verification_id。stop_execution 需 task_id，确认执行退出后释放指派，保留任务。若要关闭，再用返回的 version 作为 expected_version 调用 close 并填写 reason。convert 将 issue 转为 defect/requirement（convert_to_kind）。batch_update 批量修改任务优先级/模块/里程碑。bulk_cancel 的 status 接受逗号分隔的 wire 状态名，逐张走状态机校验，返回计数而非整卡。【坑】与 task_list/task_get/task_claim/task_update 区分：那些是执行者视角（处理自己被派发的任务），本工具可跨智能体管理整个看板。bulk_cancel 不可逆覆盖全部匹配卡，必预写 reason。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.Low,
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "管理全局任务看板")]
    // 2026-08-28 裁定：task 看板元数据（delete 受 TaskCannotHardDelete 保护仅删无历史 Backlog 任务）（用户原则：仅直接损坏/泄露用户数据需门禁）
public sealed class ManageTasksTool : PuddingToolBase<ManageTasksArgs>
{
    private readonly ITaskImages? _images;
    private readonly ITaskAgentCommandService? _commands;
    private readonly IAgentManagementGrantChecker _grants;
    private readonly ManageTasksActionExecutor _executor;
    private readonly IOptions<WorkspaceTaskFeatureOptions> _options;

    public ManageTasksTool(
        IWorkspaceTaskAdminService service,
        IOptions<WorkspaceTaskFeatureOptions> options,
        ILogger<ManageTasksTool> logger, IAgentManagementGrantChecker grants, ITaskDiscussion? discussion = null, ITaskStageActions? stages = null,
        ITaskImages? images = null, ITaskAgentCommandService? commands = null)
    {
        _images = images;
        _grants = grants;
        _commands = commands;
        _executor = new(service, discussion, stages, images);
        _options = options;
    }

    private static readonly JsonSerializerOptions ResultJson = ManageTasksActionExecutor.ResultOptions(TaskToolJson.Options);

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        ManageTasksArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        if (!_options.Value.Enabled)
        {
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(
                TaskErrorCode.CapabilityMissing,
                "Workspace task tools are disabled (WorkspaceTasks.Enabled=false)."));
        }

        if (context.PermissionEvidence is { IsAllowed: false })
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(
                TaskErrorCode.CapabilityMissing, ManageTasksActionExecutor.IsComment(args)
                    ? "本轮工具授权不允许留言，请检查工作区的工具权限。"
                    : "当前智能体没有任务管理权限。", args.TaskId));

        var allowed = context.ActiveTask == null && context.ExecutionIdentity switch
        {
            { Kind: RuntimeExecutionKind.SubAgent } or { TaskBoardRestricted: true } => false,
            { TaskBoardUserId: { } actor } => await _grants.CanUseTaskBoardAsync(context.WorkspaceId, context.AgentInstanceId, actor, ct),
            // Internal heartbeat runs have no interactive account.
            _ => await _grants.HasGrantAsync(context.WorkspaceId, context.AgentInstanceId, IAgentManagementGrantChecker.Tasks, ct)
        };
        var scopedComment = !allowed && ManageTasksActionExecutor.IsComment(args);
        if (scopedComment && !await CanCommentAsync(context, ct))
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(TaskErrorCode.CapabilityMissing,
                "当前回合不能留言，请检查智能体状态、任务指派和工作区写入权限。", args.TaskId));
        var scopedImage = !allowed && context.ActiveTask != null && ManageTasksActionExecutor.IsImageRead(args)
            && context.ExecutionIdentity is not { Kind: RuntimeExecutionKind.SubAgent };
        if (!allowed && !scopedComment && !scopedImage)
            return ToolExecutionResult.Fail("""{"error":{"code":"Forbidden","message":"当前智能体没有任务管理权限。"}}""");

        try
        {
            if (scopedImage)
            {
                var request = TaskImageRequest.From(args.TaskId, args.ArtifactId);
                var active = context.ActiveTask!;
                if (_commands == null || args.Images is { Length: > 0 } || active.WorkspaceId != context.WorkspaceId ||
                    active.AgentId != context.AgentInstanceId || active.TaskId != request.TaskId ||
                    string.IsNullOrEmpty(active.AssignmentId) ||
                    (await _commands.GetAsync(context.WorkspaceId, request.TaskId, context.AgentInstanceId, 1, ct))
                        ?.Task.ActiveAssignmentId != active.AssignmentId)
                    throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。");
                return await TaskImageResult.CreateAsync(TaskToolJson.Serialize(request), context, _images,
                    request.TaskId, null, ct, request.ArtifactId);
            }
            var result = scopedComment
                ? await _executor.PostScopedAsync(args, context, ct)
                : await _executor.ExecuteAsync(args, context.WorkspaceId, context.AgentInstanceId, ct, directory: context.WorkingDirectory);
            if (result is DagActionError failure) return ToolExecutionResult.Fail(TaskToolJson.Serialize(failure));
            var output = JsonSerializer.Serialize(result, ResultJson);
            if (result is TaskImageRequest image)
                return await TaskImageResult.CreateAsync(output, context, _images, image.TaskId, null, ct, image.ArtifactId);
            if (ManageTasksActionExecutor.IncludesImages(args, result))
                return await TaskImageResult.CreateAsync(output, context, _images,
                    (result as TaskAdminGetResult)?.Task.TaskId, result as TaskPostPage, ct);
            return ToolExecutionResult.Ok(output);
        }
        catch (StageException ex)
        {
            return ToolExecutionResult.Fail(TaskToolJson.Serialize(new { error = new { code = ex.Code } }));
        }
        catch (TaskStoreException ex)
        {
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(ex));
        }
    }

    private async Task<bool> CanCommentAsync(ToolExecutionContext context, CancellationToken ct)
    {
        var identity = context.ExecutionIdentity;
        if (identity is { Kind: RuntimeExecutionKind.SubAgent } ||
            identity is { TaskBoardRestricted: true } && context.ActiveTask == null)
            return false;
        if (identity?.TaskBoardUserId is { } actor && (string.IsNullOrWhiteSpace(actor) ||
            !await _grants.CanWriteWorkspaceAsync(context.WorkspaceId, actor, ct)))
            return false;
        var caller = await _grants.ReadCallerAsync(context.WorkspaceId, context.AgentInstanceId, ct);
        return caller != null && caller.WorkspaceId == context.WorkspaceId &&
            caller.AgentInstanceId == context.AgentInstanceId && IAgentManagementGrantChecker.IsToolEnabledResident(caller);
    }
}
