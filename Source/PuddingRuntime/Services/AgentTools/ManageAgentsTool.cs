using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.AgentTools;

[Tool("manage_agents", "管理常驻智能体和任务施工队",
    "用 list_resident 查看当前工作区常驻智能体，可创建、修改、停用、恢复或归档。创建重试沿用 operation_id。任务施工队另用批量操作。先用 list_templates 查询来源。batch_spawn 仅创建配置，重试沿用 operation_id。batch_reclaim 停止执行并保留历史。",
    ToolCategory.Orchestration, ToolPermissionLevel.Medium, SubAgentExposure = SubAgentExposure.MainAgentOnly,
    ParameterSchemaResource = "manage-agents.schema.json",
    CatalogPath = "任务与工作流/施工队", ShortDescription = "管理常驻智能体与施工队")]
public sealed class ManageAgentsTool(ITaskCrewAgentService service, IFleetTelemetryProvider? telemetry = null,
    IOptions<WorkspaceTaskFeatureOptions>? options = null)
    : PuddingToolBase<ManageAgentsArgs>
{
    private readonly ManageAgentsActionExecutor _executor = new(service, telemetry);

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(ManageAgentsArgs args,
        ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            if (options?.Value.Enabled == false || context.PermissionEvidence is not { IsAllowed: true } evidence ||
                context.ToolCallId != null && evidence.ToolCallId != context.ToolCallId ||
                context.ExecutionIdentity?.Kind == RuntimeExecutionKind.SubAgent)
                throw new CrewException(CrewError.Forbidden);
            var result = await _executor.ExecuteAsync(args, context.WorkspaceId, context.AgentInstanceId,
                ct, context.ExecutionIdentity?.VerifiedWebUserId);
            return ToolExecutionResult.Ok(result.GetRawText());
        }
        catch (CrewException ex) when (ex.Code == CrewError.OwnerUnavailable)
        {
            return ToolExecutionResult.Fail(JsonSerializer.Serialize(new
            {
                error = new { code = ex.Code.ToString(), message = "无法确认队员归属，请在已登录的对话中使用新的操作编号重新创建队员。" }
            }));
        }
        catch (CrewException ex)
        {
            return ToolExecutionResult.Fail(JsonSerializer.Serialize(new { error = new { code = ex.Code.ToString() } }));
        }
    }
}

public sealed record ManageAgentsArgs
{
    [ToolParam("batch_spawn / batch_reclaim / list_agents_in_task / list_templates / list_resident / create_resident / update_resident / set_resident_state / archive_resident")]
    public required string Action { get; init; }
    [ToolParam("指定任务 ID")] public string? BoundTaskId { get; init; }
    [ToolParam("创建常驻智能体或批建队员的幂等键")] public string? OperationId { get; init; }
    [ToolParam("每项含 name、role_tag (coder/verifier/planner/researcher)，clone_from_agent_id/template_id/cli_driver 三选一，可填 model_id、write_scopes、count (1..16)。共最多 32 人。")]
    public CrewWorker[]? Workers { get; init; }
    [ToolParam("定向回收的队员 ID，与 bound_task_id 二选一")] public string[]? AgentIds { get; init; }
    [ToolParam("回收原因")] public string? Reason { get; init; }
    [ToolParam("延长等待退出时间，仍需确认停稳")] public bool Force { get; init; }
    [ToolParam("包含已回收队员")] public bool IncludeReclaimed { get; init; }
    [ToolParam("all / builtin / cli")] public string? Kind { get; init; }

    [ToolParam("常驻智能体 ID，取自 list_resident")] public string? TargetAgentId { get; init; }
    [ToolParam("显示名称")] public string? DisplayName { get; init; }
    [ToolParam("职责描述")] public string? Description { get; init; }
    [ToolParam("模型服务商 ID")] public string? ProviderId { get; init; }
    [ToolParam("模型 ID")] public string? ModelId { get; init; }
    [ToolParam("创建常驻智能体使用的模板 ID")] public string? TemplateId { get; init; }
    [ToolParam("是否允许管理其他智能体，不影响协作和任务看板")] public bool? AllowManage { get; init; }
    [ToolParam("pause 停用，resume 启用")] public string? State { get; init; }
    [ToolParam("归档时可传列表返回的 revision，避免归档已变更的智能体")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? ExpectedRevision { get; init; }

    // Keep untrusted identity fields out of the advertised schema, including explicit nulls.
    [JsonInclude, JsonExtensionData] internal Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed class ManageAgentsActionExecutor(ITaskCrewAgentService service, IFleetTelemetryProvider? telemetry = null)
{
    public static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<JsonElement> ExecuteAsync(ManageAgentsArgs args, string workspaceId, string callerAgentId,
        CancellationToken ct, string? actorId = null)
    {
        static bool HasIdentity(Dictionary<string, JsonElement>? fields) =>
            fields?.Keys.Any(k => k.Replace("_", "").ToLowerInvariant() is "workspaceid" or "actorid" or "calleragentid") == true;
        if (HasIdentity(args.Extra) || args.Workers?.Any(w => HasIdentity(w?.Extra)) == true)
            throw new CrewException(CrewError.Forbidden);
        // The API base supplies both snake_case and normalized aliases of compound names.
        if (args.Workers?.Any(w => w?.Extra is { Count: > 0 }) == true ||
            args.Extra?.Keys.Any(k => k is not ("bound_task_id" or "operation_id" or "agent_ids" or "include_reclaimed"
                or "target_agent_id" or "display_name" or "provider_id" or "model_id" or "template_id" or "allow_manage" or "expected_revision")) == true)
            throw new CrewException(CrewError.InvalidRequest);
        if (!await service.HasGrantAsync(workspaceId, callerAgentId, IAgentManagementGrantChecker.Agents, ct))
            throw new CrewException(CrewError.Forbidden);

        var who = new CrewPrincipal(workspaceId, callerAgentId, actorId);
        if (args.Action is "list_resident" or "create_resident" or "update_resident" or "set_resident_state" or "archive_resident")
        {
            try { return await ResidentAsync(args, who, ct); }
            catch (Exception ex) when (ex is KeyNotFoundException or UnauthorizedAccessException)
            {
                throw new CrewException(CrewError.Forbidden);
            }
            catch (InvalidOperationException) { throw new CrewException(CrewError.OperationConflict); }
            catch (Exception ex) when (ex is ArgumentException or IOException or JsonException)
            {
                throw new CrewException(CrewError.InvalidRequest);
            }
        }
        if (args.TargetAgentId != null || args.DisplayName != null || args.Description != null || args.ProviderId != null ||
            args.ModelId != null || args.TemplateId != null || args.AllowManage != null || args.State != null || args.ExpectedRevision != null)
            throw new CrewException(CrewError.InvalidRequest);

        var task = args.BoundTaskId;
        object result = args.Action switch
        {
            "batch_spawn" when Valid(task) && Valid(args.OperationId) && ValidWorkers(args.Workers) =>
                await service.SpawnAsync(who, task!, args.OperationId!, args.Workers!, ct),
            "batch_reclaim" when Valid(args.Reason) &&
                (Valid(task) && args.AgentIds == null || task == null && args.AgentIds is { Length: > 0 } ids && ids.All(Valid)) =>
                await service.ReclaimAsync(who, task, args.AgentIds, args.Reason!, args.Force, ct),
            "list_agents_in_task" when Valid(task) => new
            {
                BoundTaskId = task, Agents = await service.ListAsync(workspaceId, task!, args.IncludeReclaimed, ct)
            },
            "list_templates" when args.Kind is null or "all" or "builtin" or "cli" =>
                new { Templates = await service.TemplatesAsync(who, args.Kind ?? "all", ct) },
            _ => throw new CrewException(CrewError.InvalidRequest)
        };
        if (telemetry != null && args.Action is "batch_spawn" or "batch_reclaim")
        {
            var receipt = JsonSerializer.SerializeToNode(result, Wire)!.AsObject();
            if (await telemetry.ReadAsync(who, task, ct) is { } snapshot)
                receipt["telemetry"] = JsonSerializer.SerializeToNode(snapshot, Wire);
            return JsonSerializer.SerializeToElement(receipt);
        }
        return JsonSerializer.SerializeToElement(result, Wire);
    }

    private async Task<JsonElement> ResidentAsync(ManageAgentsArgs args, CrewPrincipal who, CancellationToken ct)
    {
        if (args.BoundTaskId != null || args.Workers != null || args.AgentIds != null || args.Reason != null ||
            args.Force || args.IncludeReclaimed || args.Kind != null ||
            args.Action != "create_resident" && (args.OperationId != null || args.TemplateId != null) ||
            args.Action != "update_resident" && args.AllowManage != null ||
            args.Action != "set_resident_state" && args.State != null ||
            args.Action != "archive_resident" && args.ExpectedRevision != null)
            throw new CrewException(CrewError.InvalidRequest);

        var target = args.TargetAgentId;
        var profile = new ResidentProfile(args.DisplayName, args.Description, args.ProviderId, args.ModelId);
        var hasProfile = profile is not (null, null, null, null);
        if (args.Action is not ("create_resident" or "update_resident") && hasProfile)
            throw new CrewException(CrewError.InvalidRequest);
        if (target != null && string.Equals(target, who.AgentId, StringComparison.OrdinalIgnoreCase))
            throw new CrewException(CrewError.Forbidden);

        object result = args.Action switch
        {
            "list_resident" when target == null => new { Agents = await service.ListResidentsAsync(who, ct) },
            "create_resident" when target == null && Valid(args.DisplayName) && Valid(args.OperationId) =>
                await service.CreateResidentAsync(who, args.OperationId!, profile, args.TemplateId, ct),
            "update_resident" when Valid(target) && (hasProfile || args.AllowManage != null) =>
                await service.UpdateResidentAsync(who, target!, profile, args.AllowManage, ct),
            "set_resident_state" when Valid(target) && args.State is "pause" or "resume" =>
                await service.SetResidentStateAsync(who, target!, args.State == "resume", ct),
            "archive_resident" when Valid(target) && args.ExpectedRevision is null or >= 0 =>
                await service.ArchiveResidentAsync(who, target!, args.ExpectedRevision, ct),
            _ => throw new CrewException(CrewError.InvalidRequest)
        };
        return JsonSerializer.SerializeToElement(result, Wire);
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool ValidWorkers(CrewWorker[]? workers)
    {
        if (workers is not { Length: > 0 and <= 32 }) return false;
        var total = 0;
        foreach (var worker in workers)
        {
            if (worker == null || !Valid(worker.Name) || worker.Name!.Length > 64 ||
                worker.RoleTag is not ("coder" or "planner" or "verifier" or "researcher") ||
                worker.Count is < 1 or > 16 || (total += worker.Count) > 32) return false;
            var sources = new[] { worker.TemplateId, worker.CloneFromAgentId, worker.CliDriver };
            if (sources.Count(s => s != null) != 1 || !sources.Any(Valid)) return false;
        }
        return true;
    }
}
