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
