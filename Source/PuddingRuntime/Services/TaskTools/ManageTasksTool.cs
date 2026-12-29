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
    description: "常驻智能体可管理工作区看板，无需开启智能体管理开关。【讨论】comments 读取任务讨论，comment 用 content 公开答复，可传 reply_to、deliverable 和 document_name，勿泄露私人聊天。【消息委派】grant_peer_access / revoke_peer_access 用 task_id 和 agent_id 登记或撤销查卡与留言权限，不指派、不改状态。【何时用】创建任务、查看整个看板、分配任务给 Agent 或管理执行状态。【怎么用】action 指定操作：list/create/get/comments/comment/grant_peer_access/revoke_peer_access/update/delete/assign/run_now/submit_verification/accept/stop_execution/close/cancel/reopen/archive/mark_failed/resume/requeue/convert/batch_update/bulk_cancel。workspace_id 由运行时注入。submit_verification 需 task_id 和 expected_version，提交本卡最新正式交付物，返回 gate_run_id，仍待验收。已有验收凭据的交付用 accept 签收，需 expected_version 和 expected_verification_id。stop_execution 需 task_id，确认执行退出后释放指派，保留任务。若要关闭，再用返回的 version 作为 expected_version 调用 close 并填写 reason。convert 将 issue 转为 defect/requirement（convert_to_kind）。batch_update 批量修改任务优先级/模块/里程碑。bulk_cancel 的 status 接受逗号分隔的 wire 状态名，逐张走状态机校验，返回计数而非整卡。【坑】与 task_list/task_get/task_claim/task_update 区分：那些是执行者视角（处理自己被派发的任务），本工具可跨智能体管理整个看板。bulk_cancel 不可逆覆盖全部匹配卡，必预写 reason。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.Low,
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "管理全局任务看板")]
    // 2026-08-28 裁定：task 看板元数据（delete 受 TaskCannotHardDelete 保护仅删无历史 Backlog 任务）（用户原则：仅直接损坏/泄露用户数据需门禁）
public sealed class ManageTasksTool : PuddingToolBase<ManageTasksArgs>
{
    private readonly IAgentManagementGrantChecker _grants;
    private readonly ManageTasksActionExecutor _executor;
    private readonly IOptions<WorkspaceTaskFeatureOptions> _options;

    public ManageTasksTool(
        IWorkspaceTaskAdminService service,
        IOptions<WorkspaceTaskFeatureOptions> options,
        ILogger<ManageTasksTool> logger, IAgentManagementGrantChecker grants, ITaskDiscussion? discussion = null, ITaskStageActions? stages = null)
    {
        _grants = grants;
        _executor = new(service, discussion, stages);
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
        if (!allowed && !scopedComment)
            return ToolExecutionResult.Fail("""{"error":{"code":"Forbidden","message":"当前智能体没有任务管理权限。"}}""");

        try
        {
            var result = scopedComment
                ? await _executor.PostScopedAsync(args, context, ct)
                : await _executor.ExecuteAsync(args, context.WorkspaceId, context.AgentInstanceId, ct);
            if (result is DagActionError failure) return ToolExecutionResult.Fail(TaskToolJson.Serialize(failure));
            return ToolExecutionResult.Ok(JsonSerializer.Serialize(result, ResultJson));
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

internal sealed record DagActionError(object Error);

/// <summary>Shared board actions. Both adapters supply a trusted workspace and actor, never tool input.</summary>
public sealed class ManageTasksActionExecutor(IWorkspaceTaskAdminService service, ITaskDiscussion? discussion, ITaskStageActions? stages = null)
{
    internal static bool IsComment(ManageTasksArgs args) => NormalizeAction(args) == "comment";

    // Never enter the board dispatcher or resolve a display key across the workspace on this path.
    internal Task<TaskPost> PostScopedAsync(ManageTasksArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (discussion == null || string.IsNullOrWhiteSpace(args.TaskId) || args.AutoDispatchEnabled.HasValue)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请提供任务编号，仅提交留言。");
        return discussion.PostScopedAsync(context.WorkspaceId, args.TaskId, context.AgentInstanceId,
            CommentDraft(args), context.ActiveTask, ct);
    }

    private static TaskPostDraft CommentDraft(ManageTasksArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Content) || args.Content.Length > 32000)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请提供 1 至 32000 字的公开留言。");
        var file = string.IsNullOrWhiteSpace(args.DocumentName) ? null : System.Text.Encoding.UTF8.GetBytes(args.Content);
        return new(args.Content, args.ReplyTo, args.Deliverable, args.DocumentName, file);
    }

    // The CLI and runtime adapters keep their existing snake_case fields. Board identifiers
    // use the same names as HTTP, including an explicit null subtaskNumber on top-level tasks.
    public static JsonSerializerOptions ResultOptions(JsonSerializerOptions defaults)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            // Zero and empty strings are storage sentinels. Do not advertise them as a usable board identity.
            var number = type.Properties.FirstOrDefault(p => p.Name == "task_number")?.Get;
            JsonPropertyInfo? originalSeverity = null;
            foreach (var property in type.Properties)
            {
                if (property.Name is not ("task_number" or "subtask_number" or "display_key" or "defect_severity"
                    or "predecessor_display_key" or "successor_display_key")) continue;
                if (property.AttributeProvider is not System.Reflection.PropertyInfo member) continue;
                if (property.Name == "defect_severity")
                {
                    originalSeverity = type.CreateJsonPropertyInfo(property.PropertyType, property.Name);
                    originalSeverity.Get = property.Get;
                }
                property.Name = JsonNamingPolicy.CamelCase.ConvertName(member.Name);
                if (number != null)
                    property.ShouldSerialize = (obj, value) => number(obj) is long n && n > 0
                        || member.Name == "DefectSeverity" && value != null;
            }
            if (originalSeverity != null) type.Properties.Add(originalSeverity);
        });
        return new(defaults) { TypeInfoResolver = resolver };
    }

    public async Task<object> ExecuteAsync(ManageTasksArgs args, string workspaceId, string actorId,
        CancellationToken ct, Func<ManageTasksArgs, Task>? validateReferences = null)
    {
        if (TaskDisplayKey.Parse(args.TaskId) is { } key)
            args = args with { TaskId = await service.ResolveDisplayKeyAsync(workspaceId, key, ct) };
        if (validateReferences != null) await validateReferences(args);

        // The CLI bridge converts thrown storage exceptions to a generic error. Preserve the path for both adapters.
        try { return await ExecuteBoardAsync(args, workspaceId, actorId, ct); }
        catch (TaskStoreException e) when (e.ErrorCode is TaskErrorCode.TaskDependencyCycle or TaskErrorCode.TaskDependencySelfReference)
        {
            return new DagActionError(new { code = TaskToolErrors.ErrorCodeToString(e.ErrorCode),
                status_code = 400, e.Message, e.CyclePath });
        }
    }

    private async Task<object> ExecuteBoardAsync(ManageTasksArgs args, string workspaceId, string actorId, CancellationToken ct)
    {
        static string? Preview(string? value)
        {
            const int limit = 240;
            if (value is null || value.Length <= limit) return value;
            var end = char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
            return value[..end] + "… (verbose=true)";
        }

        var action = NormalizeAction(args);
        if (args.AutoDispatchEnabled.HasValue)
        {
            if (action is not ("create" or "update" or "batch_set_policy"))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "请用 create、update 或 batch_set_policy 设置自动派发。", args.TaskId);
            if (action == "update" && (string.IsNullOrWhiteSpace(args.TaskId) || args.ExpectedVersion is not > 0))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "请先查卡，使用 task_id 和最新的 expected_version 更改自动派发。", args.TaskId);
        }
        switch (action)
        {
            case "dag_graph" or "replace_dependencies" or "remove_dependency":
            {
                if (service is not ITaskDagActions dag) throw new TaskStoreException(TaskErrorCode.CapabilityMissing, "任务图不可用。");
                if (action == "dag_graph")
                    return await dag.DagGraphAsync(workspaceId, args.ParentTaskId, args.IncludeTerminal ?? true, ct);
                if (string.IsNullOrWhiteSpace(args.TaskId))
                    throw new TaskStoreException(TaskErrorCode.TaskDependencyInvalid, "请提供后续任务编号。");
                if (action == "replace_dependencies")
                    return await dag.ReplaceDependenciesAsync(workspaceId, args.TaskId,
                        args.DependsOnTaskIds ?? throw new TaskStoreException(TaskErrorCode.TaskDependencyInvalid, "清空前置任务请传空数组。"),
                        args.AllowEarlyResearch, args.ExpectedVersion, ct);
                if (string.IsNullOrWhiteSpace(args.PredecessorTaskId))
                    throw new TaskStoreException(TaskErrorCode.TaskDependencyInvalid, "请提供要移除的前置任务编号。");
                return new { removed = await dag.RemoveDependencyAsync(workspaceId, args.TaskId, args.PredecessorTaskId, ct) };
            }
            case "stage_list" or "stage_apply_template" or "stage_dispatch" or "stage_update_checklist"
                or "stage_deliver" or "stage_decide" or "stage_rollback" or "batch_set_policy":
                if (stages == null) throw new StageException("stage.unavailable");
                return await stages.ExecuteAgentAsync(workspaceId, actorId, action, args.TaskId, new()
                {
                    StageId = args.StageId, AgentId = args.AgentId, TemplateId = args.TemplateId,
                    ExpectedVersion = args.ExpectedVersion, ExpectedTaskVersion = args.ExpectedTaskVersion,
                    TaskIds = args.TaskIds?.ToArray(), AutoStart = args.AutoStart, InitializeStages = args.InitializeStages,
                    AutoDispatchEnabled = args.AutoDispatchEnabled, DispatchPolicyTemplateId = args.DispatchPolicyTemplateId,
                    VerificationRulePackIds = args.VerificationRulePackIds, Priority = args.Priority,
                    ExecutionWindow = args.ExecutionWindow, PreferredAgentId = args.PreferredAgentId,
                    Items = args.Items, TargetStageKey = args.TargetStageKey, Decision = args.Decision, Reason = args.Reason,
                    Summary = args.Summary, Evidence = args.Evidence, Branch = args.Branch, Worktree = args.Worktree,
                    HeadCommit = args.HeadCommit, ExecutedChecks = args.ExecutedChecks, ChangedFilesSummary = args.ChangedFilesSummary,
                    DeliveryId = args.DeliveryId
                }, ct);
            case "grant_peer_access":
            case "revoke_peer_access":
                if (discussion == null || string.IsNullOrWhiteSpace(args.TaskId) || string.IsNullOrWhiteSpace(args.AgentId))
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请提供任务编号和协作智能体编号。");
                return await discussion.SetPeerAccessAsync(workspaceId, args.TaskId, args.AgentId, actorId,
                    action == "grant_peer_access", ct, args.Worktree, args.Branch);
            case "comments":
            case "comment":
            {
                if (discussion == null || string.IsNullOrWhiteSpace(args.TaskId) || string.IsNullOrWhiteSpace(actorId))
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "无法访问任务讨论，请检查任务编号和智能体身份。");
                if (action == "comments")
                    return await discussion.ReadAsync(workspaceId, args.TaskId, args.Before, ct);
                return await discussion.PostAsAgentAsync(workspaceId, args.TaskId, actorId, CommentDraft(args), ct);
            }
            case "list":
            {
                var page = await service.ListTasksAsync(new TaskAdminListQuery
                {
                    WorkspaceId = workspaceId,
                    Status = args.Status,
                    BoardColumn = args.BoardColumn,
                    AgentId = args.AgentId,
                    Priority = args.Priority,
                    Query = args.Q, SortBy = args.SortBy, SortDir = args.SortDir, DefectSeverity = args.DefectSeverity,
                    Limit = args.Limit ?? 50,
                    Cursor = args.Cursor,
                    // Stage 2（D2/D5）：children_of 按母卡过滤；include_child_summary 附带只读子卡计数（D3）。
                    ParentTaskId = args.ChildrenOf,
                    IncludeChildSummary = args.IncludeChildSummary ?? false,
                }, ct);
                if (args.Verbose) return page;
                // Keep pagination, task identity, CAS and relationships on the wire.
                // Managers need the opt-in bit to distinguish manual work from queued work.
                return new
                {
                    page.Total, page.NextCursor,
                    Items = page.Items.Select(item => new
                    {
                        item.TaskId, item.TaskNumber, item.SubtaskNumber, item.DisplayKey,
                        item.Title, item.Status, item.Priority, item.BoardColumn, item.Version,
                        item.PreferredAgentId, item.AutoDispatchEnabled, item.ActiveAssignmentId, item.ProgressPercent,
                        item.ParentTaskId, item.ParallelGroup, item.IsContainer, item.ChildCount, item.CompletedChildCount,
                        UpdatedAtUtc = item.UpdatedAtUtc.UtcDateTime, item.DueAtUtc, item.Resolution, item.ConvertedToTaskId,
                        item.TaskType, WorkItemKind = item.WorkItemKind == "task" ? null : item.WorkItemKind,
                        item.ModuleId, item.MilestoneId, item.DefectSeverity
                    })
                };
            }
            case "create":
            {
                return await service.CreateTaskAsync(new TaskAdminCreateRequest
                {
                    WorkspaceId = workspaceId,
                    DispatchPolicyTemplateId = args.DispatchPolicyTemplateId,
                    VerificationRulePackIds = args.VerificationRulePackIds,
                    Title = args.Title!,
                    Description = args.Description,
                    AcceptanceCriteria = args.AcceptanceCriteria,
                    Priority = args.Priority,
                    ExecutionWindow = args.ExecutionWindow,
                    PreferredAgentId = args.PreferredAgentId,
                    AutoDispatchEnabled = args.AutoDispatchEnabled ?? false,
                    TaskType = args.TaskType,
                    WorkItemKind = args.WorkItemKind,
                    ModuleId = args.ModuleId,
                    MilestoneId = args.MilestoneId,
                    DefectSeverity = args.DefectSeverity,
                    NotBeforeUtc = ParseUtc(args.NotBeforeUtc, "not_before_utc"),
                    DueAtUtc = ParseUtc(args.DueAtUtc, "due_at_utc"),
                    SortOrder = args.SortOrder,
                    ParentTaskId = args.ParentTaskId,
                    DependsOnTaskIds = args.DependsOnTaskIds,
                    ReplaceDependencies = args.ReplaceDependencies,
                    ParallelGroup = args.ParallelGroup,
                    AllowEarlyResearch = args.AllowEarlyResearch,
                    LabelNames = args.LabelNames,
                    ChecklistItems = args.ChecklistItems,
                    WriteScopes = args.WriteScopes,
                    ActorId = actorId,
                }, ct);
            }
            case "get":
            {
                var result = await service.GetTaskAsync(workspaceId, args.TaskId!, args.IncludeChildren ?? false,
                    includeVerification: true, ct: ct);
                if (result is null)
                {
                    throw new TaskStoreException(
                        TaskErrorCode.TaskNotFound,
                        $"Task '{args.TaskId}' not found.",
                        args.TaskId);
                }

                if (args.Verbose) return result;
                var task = result.Task;
                return result with
                {
                    Task = task with
                    {
                        Description = task.Archived ? null : Preview(task.Description),
                        AcceptanceCriteria = Preview(task.AcceptanceCriteria),
                        ProgressSummary = Preview(task.ProgressSummary),
                        BlockerReason = Preview(task.BlockerReason),
                        FailureReason = Preview(task.FailureReason)
                    },
                    DependencyTree = Preview(result.DependencyTree),
                    RecentEvents = task.Archived ? [] : result.RecentEvents.TakeLast(2).ToArray()
                };
            }
            case "update":
            {
                return await service.UpdateTaskAsync(new TaskAdminUpdateRequest
                {
                    WorkspaceId = workspaceId,
                    TaskId = args.TaskId!,
                    ExpectedVersion = args.ExpectedVersion,
                    DispatchPolicyTemplateId = args.DispatchPolicyTemplateId,
                    VerificationRulePackIds = args.VerificationRulePackIds,
                    Title = args.Title,
                    Description = args.Description,
                    AcceptanceCriteria = args.AcceptanceCriteria,
                    Priority = args.Priority,
                    ExecutionWindow = args.ExecutionWindow,
                    PreferredAgentId = args.PreferredAgentId,
                    AutoDispatchEnabled = args.AutoDispatchEnabled,
                    TaskType = args.TaskType,
                    WorkItemKind = args.WorkItemKind,
                    ModuleId = args.ModuleId,
                    ClearModule = args.ClearModule ?? false,
                    MilestoneId = args.MilestoneId,
                    ClearMilestone = args.ClearMilestone ?? false,
                    DefectSeverity = args.DefectSeverity,
                    ClearDefectSeverity = args.ClearDefectSeverity ?? false,
                    Status = args.Status,
                    NotBeforeUtc = ParseUtc(args.NotBeforeUtc, "not_before_utc"),
                    DueAtUtc = ParseUtc(args.DueAtUtc, "due_at_utc"),
                    SortOrder = args.SortOrder,
                    ParentTaskId = args.ParentTaskId,
                    ClearParent = args.ClearParent ?? false,
                    DependsOnTaskIds = args.DependsOnTaskIds,
                    ReplaceDependencies = args.ReplaceDependencies,
                    ParallelGroup = args.ParallelGroup,
                    AllowEarlyResearch = args.AllowEarlyResearch,
                    LabelNames = args.LabelNames,
                    ChecklistItems = args.ChecklistItems,
                    ActorId = actorId,
                }, ct);
            }
            case "convert" when string.IsNullOrWhiteSpace(args.TaskId) || string.IsNullOrWhiteSpace(args.ConvertToKind):
                throw new TaskStoreException(
                    TaskErrorCode.PolicyInvalid,
                    "convert 需要 task_id 和 convert_to_kind（defect / requirement）。",
                    args.TaskId);
            case "convert":
            {
                return await service.ConvertIssueAsync(new TaskAdminConvertRequest
                {
                    WorkspaceId = workspaceId,
                    TaskId = args.TaskId!,
                    ConvertToKind = args.ConvertToKind!,
                    Title = args.Title,
                    Description = args.Description,
                    Priority = args.Priority,
                    ExpectedVersion = args.ExpectedVersion,
                    ActorId = actorId,
                }, ct);
            }
            case "batch_update":
            {
                return await service.BatchUpdateAsync(new TaskAdminBatchUpdateRequest
                {
                    WorkspaceId = workspaceId,
                    TaskIds = args.TaskIds ?? [],
                    Priority = args.Priority,
                    ModuleId = args.ModuleId,
                    ClearModule = args.ClearModule ?? false,
                    MilestoneId = args.MilestoneId,
                    ClearMilestone = args.ClearMilestone ?? false,
                    ActorId = actorId,
                }, ct);
            }
            case "delete":
            {
                var deleted = await service.DeleteTaskAsync(workspaceId, args.TaskId!, ct);
                if (!deleted)
                {
                    throw new TaskStoreException(
                        TaskErrorCode.TaskCannotHardDelete,
                        $"Task '{args.TaskId}' cannot be hard-deleted (only history-free Backlog tasks can be deleted).",
                        args.TaskId);
                }

                return deleted;
            }
            // 看板卡 2a92b3ed / 用户 2026-09-19 指令：批量收敛。
            // 实现要点：① 每张卡仍走 ApplyCommandAsync，状态机逐卡校验，不绕过不变量；
            // ② 不用游标分页 —— 取消会改变过滤集，keyset 游标会跳过未处理项，因此反复取
            //    「该状态的首页」直到集合为空；③ 返回紧凑计数而非整卡 JSON（否则一次批量
            //    会向上下文灌入数百 KB 无价值数据）。
            case "bulk_cancel":
            {
                var statusWires = (args.Status ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (statusWires.Length == 0)
                {
                    throw new TaskStoreException(
                        TaskErrorCode.TaskInvalidTransition,
                        "bulk_cancel requires status=<wire status list>, e.g. status=Backlog,Ready,NeedsReview.");
                }

                var cancelledIds = new List<string>();
                var failures = new List<string>();

                foreach (var statusWire in statusWires)
                {
                    // 安全阀：单状态最多 200 轮，每轮最多 100 张。
                    for (var round = 0; round < 200; round++)
                    {
                        var page = await service.ListTasksAsync(new TaskAdminListQuery
                        {
                            WorkspaceId = workspaceId,
                            Status = statusWire,
                            Limit = 100,
                        }, ct);

                        if (page.Items.Count == 0)
                        {
                            break;
                        }

                        var progressed = false;
                        foreach (var item in page.Items)
                        {
                            try
                            {
                                await service.ApplyCommandAsync(new TaskAdminCommandRequest
                                {
                                    WorkspaceId = workspaceId,
                                    TaskId = item.TaskId,
                                    Command = "cancel",
                                    ExpectedVersion = item.Version,
                                    Reason = args.Reason,
                                    Force = args.Force ?? false,
                                    ActorId = actorId,
                                }, ct);
                                cancelledIds.Add(item.TaskId);
                                progressed = true;
                            }
                            catch (TaskStoreException ex)
                            {
                                failures.Add(TaskToolErrors.BuildErrorJson(ex));
                            }
                        }

                        // 整轮零进展即退出，避免不可取消项造成死循环。
                        if (!progressed)
                        {
                            break;
                        }
                    }
                }

                return new
                {
                    cancelled_count = cancelledIds.Count,
                    cancelled_task_ids = cancelledIds,
                    failed_count = failures.Count,
                    failures,
                };
            }
            case "accept" when string.IsNullOrWhiteSpace(args.TaskId) || args.ExpectedVersion is not > 0 ||
                                    string.IsNullOrWhiteSpace(args.ExpectedVerificationId):
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "签收需要 task_id、expected_version 和查卡所得的 expected_verification_id。", args.TaskId);
            case "submit_verification" when string.IsNullOrWhiteSpace(actorId) || string.IsNullOrWhiteSpace(workspaceId):
                throw new TaskStoreException(
                    TaskErrorCode.CapabilityMissing, "提交验收需要任务管理权限和工作区身份。", args.TaskId);
            case "submit_verification" when string.IsNullOrWhiteSpace(args.TaskId) || args.ExpectedVersion is null or <= 0:
                throw new TaskStoreException(
                    TaskErrorCode.TaskVersionConflict, "提交验收需要 task_id 和有效的 expected_version。", args.TaskId);
            case "stop_execution" when string.IsNullOrWhiteSpace(actorId) || string.IsNullOrWhiteSpace(workspaceId):
                throw new TaskStoreException(
                    TaskErrorCode.CapabilityMissing, "无法停止执行，请检查工作区身份和任务管理权限。", args.TaskId);
            case "stop_execution" when string.IsNullOrWhiteSpace(args.TaskId) || args.ExpectedVersion is <= 0:
                throw new TaskStoreException(
                    TaskErrorCode.TaskInvalidTransition, "stop_execution 需要 task_id，填写 expected_version 时请使用正整数。", args.TaskId);
            case "accept":
            case "submit_verification":
            case "stop_execution":
            case "assign":
            case "run_now":
            case "close":
            case "cancel":
            case "reopen":
            case "archive":
            case "mark_failed":
            case "resume":
            case "requeue":
            {
                var result = await service.ApplyCommandAsync(new TaskAdminCommandRequest
                {
                    WorkspaceId = workspaceId,
                    TaskId = args.TaskId!,
                    Command = action,
                    DeliverableId = args.DeliverableId,
                    ExpectedVerificationId = args.ExpectedVerificationId,
                    ExpectedVersion = args.ExpectedVersion,
                    AgentId = args.AgentId,
                    SkipDispatch = args.SkipDispatch ?? false,
                    Worktree = args.Worktree,
                    Branch = args.Branch,
                    WindowDecision = args.WindowDecision,
                    Reason = args.Reason,
                    Force = args.Force ?? false,
                    ActorId = actorId,
                }, ct);
                return (object?)result.Verification ?? result;
            }
            default:
                throw new TaskStoreException(
                    TaskErrorCode.TaskInvalidTransition,
                    $"unknown action '{action}'");
        }
    }

    private static string NormalizeAction(ManageTasksArgs args)
    {
        var action = args.Action ?? args.Command;
        return string.IsNullOrWhiteSpace(action) ? string.Empty : action.Trim().ToLowerInvariant();
    }

    private static DateTimeOffset? ParseUtc(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        throw new FormatException($"{field} must be a valid ISO8601 timestamp, got '{value}'.");
    }
}

/// <summary>manage_tasks 参数。</summary>
public sealed record ManageTasksArgs
{
    [ToolParam("调度策略模板编号")] public string? DispatchPolicyTemplateId { get; init; }
    [ToolParam("验收规则包编号")] public string[]? VerificationRulePackIds { get; init; }
    [ToolParam("阶段编号")] public string? StageId { get; init; }
    [ToolParam("应用的模板编号")] public string? TemplateId { get; init; }
    [ToolParam("任务当前版本")] public int? ExpectedTaskVersion { get; init; }
    [ToolParam("初始化阶段链")] public bool? InitializeStages { get; init; }
    [ToolParam("自动开始")] public bool? AutoStart { get; init; }
    [ToolParam("逐项填写 item_id、checked 和 evidence")] public StageCheckInput[]? Items { get; init; }
    [ToolParam("打回目标阶段")] public string? TargetStageKey { get; init; }
    [ToolParam("独立验收结论 passed 或 rejected")] public string? Decision { get; init; }
    [ToolParam("本轮交付编号")] public string? DeliveryId { get; init; }
    [ToolParam("交付摘要")] public string? Summary { get; init; }
    [ToolParam("交付证据")] public string? Evidence { get; init; }
    [ToolParam("提交号")] public string? HeadCommit { get; init; }
    [ToolParam("改动摘要")] public string? ChangedFilesSummary { get; init; }
    [ToolParam("执行的检查与结果")] public string[]? ExecutedChecks { get; init; }
    [ToolParam("assign 专用：设为 true 时直接将 Backlog/Ready 置为 Assigned 并绑定 agent_id（可附 worktree/branch），不触发二次自动派单")] public bool? SkipDispatch { get; init; }

    [ToolParam("提交验收时指定本任务最新正式交付留言的 comment_id")]
    public string? DeliverableId { get; init; }

    [ToolParam("accept 签收时传 get 返回的 verification_id，仅适用于已有有效验收凭据的交付")]
    public string? ExpectedVerificationId { get; init; }

    [ToolParam("操作：list/create/get/comments/comment/grant_peer_access/revoke_peer_access/update/delete/convert/batch_update/assign/run_now/submit_verification/accept/stop_execution/close/cancel/reopen/archive/mark_failed/resume/requeue/bulk_cancel/dag_graph/replace_dependencies/remove_dependency/stage_list/stage_apply_template/stage_dispatch/stage_update_checklist/stage_deliver/stage_decide/stage_rollback/batch_set_policy")]
    public string? Action { get; init; }

    [ToolParam("list/get 默认只返回摘要。设为 true 可查看完整调度配置、正文和近期历史。")]
    public bool Verbose { get; init; }

    [ToolParam("comment 的公开留言正文，仅包含可以共享到任务的内容")]
    public string? Content { get; init; }

    [ToolParam("引用同一任务下的 comment_id")]
    public string? ReplyTo { get; init; }

    [ToolParam("标记为待验收交付物，建议正文写明 branch、head_commit、changed_files_summary、executed_checks（命令和通过数），不自动完成任务")]
    public bool Deliverable { get; init; }

    [ToolParam("将留言正文同时保存为 UTF-8 文档，提供文件名即可，不接受路径")]
    public string? DocumentName { get; init; }

    [ToolParam("comments 读取更早的讨论，使用上页返回的 before 值")]
    public long? Before { get; init; }

    // —— list ——
    [ToolParam("wire Status 过滤（Backlog/Ready/Deferred/Reserved/Assigned/NeedsReview/InProgress/Blocked/Completed/Failed/Cancelled/Closed/Archived），与 board_column 互斥；update 时表示显式目标状态")]
    public string? Status { get; init; }

    [ToolParam("wire BoardColumn 过滤（Backlog/Todo/InProgress/Done/Failed），与 status 互斥")]
    public string? BoardColumn { get; init; }

    [ToolParam("grant_peer_access 可与 branch 一起登记工作树绝对路径")]
    public string? Worktree { get; init; }

    [ToolParam("grant_peer_access 登记工作树的 Git 分支名")]
    public string? Branch { get; init; }

    [ToolParam("按 Agent ID 过滤（跨 Agent 视图）；assign/run_now 或登记、撤销协作时表示目标 Agent")]
    public string? AgentId { get; init; }

    [ToolParam("wire Priority 过滤 / 任务优先级（p0/p1/p2/p3，create 默认 p3）")]
    public string? Priority { get; init; }

    [ToolParam("分页大小 1..100，默认 50")]
    public int? Limit { get; init; }

    [ToolParam("list 按任务编号、标题或任务 ID 搜索")]
    public string? Q { get; init; }

    [ToolParam("list 排序字段（number、createdAt、updatedAt、priority），默认 number")]
    public string? SortBy { get; init; }

    [ToolParam("list 排序方向（desc、asc），默认 desc")]
    public string? SortDir { get; init; }

    [ToolParam("沿用相同筛选和排序时上一页返回的游标")]
    public string? Cursor { get; init; }

    // —— Stage 2：母/子层级（D1/D2/D3/D4/D5）——
    [ToolParam("母卡任务 ID（list 时等价于 children_of：只列该母卡的子卡）")]
    public string? ChildrenOf { get; init; }

    [ToolParam("list 时是否附带只读子卡摘要（child_count / completed_child_count / is_container）；默认 false")]
    public bool? IncludeChildSummary { get; init; }

    // —— create/get/update/delete ——
    [ToolParam("完整任务 ID 或看板编号，如 444、#444、#444_02（get/update/delete/命令操作必填）")]
    public string? TaskId { get; init; }

    [ToolParam("任务标题（create 必填）")]
    public string? Title { get; init; }

    [ToolParam("任务描述")]
    public string? Description { get; init; }

    [ToolParam("验收标准")]
    public string? AcceptanceCriteria { get; init; }

    [ToolParam("wire 执行窗口 inherit/anytime/off_peak_only（create 默认 inherit）")]
    public string? ExecutionWindow { get; init; }

    [ToolParam("偏好 Agent ID")]
    public string? PreferredAgentId { get; init; }

    [ToolParam("create/update：已获准执行的叶子任务设为 true，填写描述、验收标准、任务类型和前置依赖，验收通过后接力。新建默认 false，更新需 expected_version，省略则不变。")]
    public bool? AutoDispatchEnabled { get; init; }

    [ToolParam("任务类型（create/update；不传=general；小写归一，≤64 字符，超长报结构化错误）")]
    public string? TaskType { get; init; }

    [ToolParam("最早可执行时间 ISO8601")]
    public string? NotBeforeUtc { get; init; }

    [ToolParam("截止时间 ISO8601")]
    public string? DueAtUtc { get; init; }

    [ToolParam("排序序号")]
    public long? SortOrder { get; init; }

    [ToolParam("期望版本（update/命令操作 CAS，缺省用当前版本；stop_execution 建议传入所见任务的正整数版本）")]
    public int? ExpectedVersion { get; init; }

    [ToolParam("父任务 ID（create/update 设置或改挂母卡，单层，仅管理者可写）。创建母卡后取返回 JSON 的 task.task_id。若未取得，请先查询已有任务，避免重复创建。")]
    public string? ParentTaskId { get; init; }

    [ToolParam("update 时显式清除父关系（脱挂为顶层；与 parent_task_id 互斥；不传 = 不变更）")]
    public bool? ClearParent { get; init; }

    [ToolParam("wire 工作项类型（requirement/defect/issue/task；create/update；缺省 task）")]
    public string? WorkItemKind { get; init; }

    [ToolParam("所属模块目录 ID（create/update；单归属，可空 = 未归类）")]
    public string? ModuleId { get; init; }

    [ToolParam("update 时显式清除模块归属（设为未归类；与 module_id 互斥）")]
    public bool? ClearModule { get; init; }

    [ToolParam("所属排期 / 里程碑 ID（create/update；可空 = 未排期）")]
    public string? MilestoneId { get; init; }

    [ToolParam("update 时显式清除排期 / 里程碑归属（与 milestone_id 互斥）")]
    public bool? ClearMilestone { get; init; }

    [ToolParam("wire 缺陷严重程度（blocker/critical/major/minor；list/create/update；仅 defect 单据有意义）")]
    public string? DefectSeverity { get; init; }

    [ToolParam("update 时显式清除缺陷严重程度（与 defect_severity 互斥）")]
    public bool? ClearDefectSeverity { get; init; }

    [ToolParam("convert：问题单转目标单据类型 wire（仅 defect / requirement）；配合 action=convert 把 issue 转为 defect/requirement 并保留跳转链接")]
    public string? ConvertToKind { get; init; }

    [ToolParam("彩色标签名称列表（create/update；不存在则自动建标签；整组替换该任务标签；空数组 = 清空）")]
    public IReadOnlyList<string>? LabelNames { get; init; }

    [ToolParam("结构化验收清单条目标题列表（create/update；按标题幂等追加，check_kind 默认 manual，不清空已有）")]
    public IReadOnlyList<string>? ChecklistItems { get; init; }

    [ToolParam("create：预计写入的仓库相对路径列表，拆分子任务时可按目录自动匹配模块，显式 module_id 优先")]
    public string[]? WriteScopes { get; init; }

    [ToolParam("batch_update：目标任务 ID 列表（1..200，去重保序；配合 priority / module_id / clear_module / milestone_id / clear_milestone 批量变更）")]
    public IReadOnlyList<string>? TaskIds { get; init; }

    [ToolParam("create/update 时建立看板卡依赖（本卡为后继，数组为前置任务 ID；幂等；自依赖/成环/前置缺失 fail-closed 报错）")]
    public IReadOnlyList<string>? DependsOnTaskIds { get; init; }

    [ToolParam("并行组名称，最多 64 字符，空字符串清除")]
    public string? ParallelGroup { get; init; }
    [ToolParam("整体替换前置任务，传空数组清空")]
    public bool ReplaceDependencies { get; init; }
    [ToolParam("前置未完成时允许提前做只读调研")]
    public bool AllowEarlyResearch { get; init; }
    [ToolParam("dag_graph 是否包含已结束的任务，默认包含")]
    public bool? IncludeTerminal { get; init; }
    [ToolParam("remove_dependency 要移除的前置任务编号")]
    public string? PredecessorTaskId { get; init; }

    [ToolParam("get 时是否内联直接子卡列表（children）；默认 false")]
    public bool? IncludeChildren { get; init; }

    // —— 命令操作 ——
    [ToolParam("命令：assign/run_now/submit_verification/accept/stop_execution/close/cancel/reopen/archive/mark_failed/resume/requeue（等价于 action，二选一）")]
    public string? Command { get; init; }

    [ToolParam("run_now 的窗口决策")]
    public string? WindowDecision { get; init; }

    [ToolParam("close/cancel/reopen/archive/mark_failed/resume/requeue 的原因")]
    public string? Reason { get; init; }

    [ToolParam("archive/cancel 时显式级联：先取消未终态子卡再归档/取消母卡（默认 false 则 fail-closed 拒结）")]
    public bool? Force { get; init; }
}
