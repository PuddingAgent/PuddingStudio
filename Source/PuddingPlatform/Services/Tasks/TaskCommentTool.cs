using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

public static class CrewTaskAccess
{
    public static bool IsWorker(AgentInstanceManifest? caller, string workspace, string agent) =>
        caller is { Lifecycle: "TaskBound", BoundTaskId.Length: > 0, IsEnabled: true, IsFrozen: false,
            ReclaimedAtUtc: null, CliBinding: null, Capabilities.AllowTools: true,
            Crew: { Driver: "builtin", RoleTag: "coder" or "owner" or "planner" or "researcher" } } &&
        caller.WorkspaceId == workspace && caller.AgentInstanceId == agent;

    internal static bool CanExecute(AgentInstanceManifest? caller, string workspace, string agent,
        string taskId, string? parentTaskId) =>
        IsWorker(caller, workspace, agent) && (caller!.BoundTaskId == taskId || caller.BoundTaskId == parentTaskId);
}

public sealed record TaskCommentArgs
{
    [ToolParam("当前任务完整编号。")] public required string TaskId { get; init; }
    [ToolParam("工作目录内的图片相对路径，最多 4 张。用 {{image:1}} 指定位置或附在文末。")] public string[]? Images { get; init; }
    [ToolParam("公开留言，最多 16000 字符。")] public required string Content { get; init; }
}

/// <summary>Use the same transactional assignment check and retry semantics as the assignment Hub.</summary>
[Tool("task_comment", "任务留言", "在当前指派给你的任务下公开留言。请勿引用私人对话。仅留言，不提交验收。",
    ToolCategory.Orchestration, ToolPermissionLevel.Low,
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "在当前任务留言")]
public sealed class TaskCommentTool(ITaskAgentCommandService commands,
    IDbContextFactory<PlatformDbContext> factory, IOptions<WorkspaceTaskFeatureOptions> options, ITaskImages? images = null)
    : PuddingToolBase<TaskCommentArgs>, IContextualPuddingToolSource
{
    private readonly TaskDiscussionService _board = new(factory);

    // Only the task-bound bridge grants this session capability. Never mount it for a resident or CLI.
    public long Revision => 0;
    public IReadOnlyList<IPuddingTool> ListTools(ToolExecutionContext context) => Granted(context) ? [this] : [];

    private bool Granted(ToolExecutionContext context) =>
        context.AgentInstanceId.StartsWith("crew.", StringComparison.Ordinal) &&
        context.CapabilityPolicy is { EnforceToolAllowlist: true } policy &&
        policy.AllowedToolNames.Contains(Descriptor.ToolId, StringComparer.OrdinalIgnoreCase);

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        TaskCommentArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(TaskErrorCode.CapabilityMissing, "任务看板未启用。"));
        if (string.IsNullOrWhiteSpace(args.TaskId) || string.IsNullOrWhiteSpace(args.Content) || args.Content.Length > 16000)
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(TaskErrorCode.PolicyInvalid, "请提供任务编号和不超过 16000 字符的留言。"));

        try
        {
            var card = !Granted(context) ? null :
                await commands.GetAsync(context.WorkspaceId, args.TaskId, context.AgentInstanceId, 1, ct);
            if (card?.ActiveAssignment?.AssignmentId is not { Length: > 0 } assignment ||
                context.ActiveTask is { } active && (active.TaskId != args.TaskId || active.AssignmentId != assignment ||
                    active.AgentId != context.AgentInstanceId || active.WorkspaceId != context.WorkspaceId))
                return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(TaskErrorCode.TaskNotFound, "找不到此任务。", args.TaskId));

            if (args.Images is { Length: > 0 })
            {
                if (images == null) throw new TaskStoreException(TaskErrorCode.CapabilityMissing, "暂时无法添加图片。");
                args = args with { Content = await images.EmbedAsync(context.WorkspaceId, context.WorkingDirectory,
                    args.Content, args.Images, ct) };
                if (args.Content.Length > 16000)
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "图片链接和留言合计不能超过 16000 字符。");
            }
            var call = context.ToolCallId ?? context.ExecutionIdentity?.ToolCallId;
            var id = string.IsNullOrWhiteSpace(call) ? Guid.NewGuid().ToString("N") :
                Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    context.WorkspaceId, context.AgentInstanceId, context.SessionId, run = context.ExecutionIdentity?.RunId,
                    args.TaskId, assignment, call
                })))[..32];
            var post = await _board.PostPeerAsync(context.WorkspaceId, args.TaskId, context.AgentInstanceId,
                args.Content, id, ct, boundAssignmentId: assignment);
            return ToolExecutionResult.Ok(JsonSerializer.Serialize(new { task_id = args.TaskId, comment_id = post.CommentId }));
        }
        catch (TaskStoreException ex)
        {
            return ToolExecutionResult.Fail(TaskToolErrors.BuildErrorJson(ex));
        }
    }
}
