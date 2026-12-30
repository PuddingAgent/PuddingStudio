using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.TaskTools;

public sealed record TaskCommentsArgs
{
    [ToolParam("任务编号。")] public required string TaskId { get; init; }
    [ToolParam("上页返回的 before 值，读取更早留言。")] public long? Before { get; init; }
}

[Tool("task_comments", "查看任务留言", "读取指派给自己的任务留言和附图，可用 before 翻页。",
    ToolCategory.Orchestration, ToolPermissionLevel.Low,
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "查看任务留言")]
public sealed class TaskCommentsTool(ITaskAgentCommandService commands, IOptions<WorkspaceTaskFeatureOptions> options,
    ITaskDiscussion discussion, ITaskImages? images = null) : PuddingToolBase<TaskCommentsArgs>
{
    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(TaskCommentsArgs args, ToolExecutionContext context,
        CancellationToken ct)
    {
        try
        {
            if (!options.Value.Enabled || args.Before is <= 0 || string.IsNullOrWhiteSpace(args.TaskId))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请检查任务编号、看板设置和翻页参数。");
            var id = await TaskToolGuard.ResolveTaskIdAsync(args.TaskId, context, commands, ct);
            var card = await commands.GetAsync(context.WorkspaceId, id, context.AgentInstanceId, 1, ct);
            if (card == null || !TaskToolGuard.MatchesCrewTurn(context, card))
                throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。");
            var page = await discussion.ReadAsync(context.WorkspaceId, card.Task.TaskId, args.Before, ct);
            return await TaskImageResult.CreateAsync(TaskToolJson.Serialize(page), context, images, null, page, ct);
        }
        catch (TaskStoreException e)
        {
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(e));
        }
    }
}

internal static class TaskImageResult
{
    public static async Task<ToolExecutionResult> CreateAsync(string text, ToolExecutionContext context,
        ITaskImages? images, string? taskId, TaskPostPage? page, CancellationToken ct)
    {
        // ADR-077 only allows native tool images on Responses. Never forge another user message.
        if (images == null || context.CallerLlmSnapshot is not { SupportsVision: true } route ||
            !string.Equals(route.Protocol, "responses", StringComparison.OrdinalIgnoreCase))
            return ToolExecutionResult.Ok(text);
        var ids = await images.ReadAsync(context.WorkspaceId, taskId, page, ct);
        return ids.Count == 0 ? ToolExecutionResult.Ok(text) :
            ToolExecutionResult.OkWithParts(text, ids.Select(id => new LlmImagePart(id)).ToArray());
    }
}
