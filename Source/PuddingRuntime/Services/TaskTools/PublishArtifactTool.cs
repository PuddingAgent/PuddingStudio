using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.TaskTools;

[Tool(id: "publish_artifact", name: "归档任务制成品",
    description: "将当前任务的安装包、压缩包或报告归档到工作区，自动绑定任务和 Git HEAD。可指定 release_id 加入版本草稿。返回 SHA-256 和下载地址。",
    category: ToolCategory.Orchestration, permission: ToolPermissionLevel.Medium,
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "归档任务制成品")]
public sealed class PublishArtifactTool(IServiceScopeFactory scopes, IOptions<WorkspaceTaskFeatureOptions> options)
    : PuddingToolBase<PublishArtifactArgs>
{
    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(PublishArtifactArgs args,
        ToolExecutionContext context, CancellationToken ct)
    {
        var task = context.ActiveTask;
        if (!options.Value.Enabled || task == null || task.WorkspaceId != context.WorkspaceId ||
            task.AgentId != context.AgentInstanceId || args.TaskId != null && args.TaskId != task.TaskId ||
            string.IsNullOrWhiteSpace(context.WorkingDirectory))
            return ToolExecutionResult.Fail("请在已认领任务的工作目录中归档文件。");

        await using var scope = scopes.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<ITaskArtifactPublisher>();
        var result = await publisher.PublishAsync(task.WorkspaceId, task.AgentId, task.TaskId, task.AssignmentId,
            context.WorkingDirectory, args, ct);
        return ToolExecutionResult.Ok(TaskToolJson.Serialize(result));
    }
}
