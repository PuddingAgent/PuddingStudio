using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tools;

namespace PuddingHost.Services;

internal sealed record PeekPeerArgs
{
    [ToolParam("本轮同伴的完整智能体 ID，用 list_agents 查询。")]
    public required string PeerId { get; init; }
    [ToolParam("summary 看摘要，recent 看最近步骤，delta 看新增步骤。")]
    public string? DetailLevel { get; init; }
    [ToolParam("delta 需要上次返回的 cursor_seq。")]
    public long? SinceSeq { get; init; }
    [ToolParam("最近步骤数，默认 5，最多 20。")]
    public int? Limit { get; init; }
}

internal sealed record SteerPeerArgs
{
    [ToolParam("本轮同伴的完整智能体 ID。")]
    public required string PeerId { get; init; }
    [ToolParam("本次插话的唯一编号，重试请沿用。")]
    public required string OperationId { get; init; }
    [ToolParam("给同伴的简短协作建议，最多 2048 字节。")]
    public required string Message { get; init; }
    [ToolParam("仅支持 soft，不中断对方。")]
    public string SteerMode { get; init; } = "soft";
    [ToolParam("产物路径、卡号或链接，最多 8 个。")]
    public string[]? ArtifactRefs { get; init; }
}

internal abstract class StudioPeerTool<T> : PuddingToolBase<T> where T : class
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(T args, ToolExecutionContext context, CancellationToken ct)
    {
        if (context.PermissionEvidence is { IsAllowed: false } || context.ActiveTask != null ||
            context.ExecutionIdentity is not { Kind: RuntimeExecutionKind.ConversationTurn,
                TaskBoardRestricted: false, PeerTurn: { } turn })
            return Task.FromResult(ToolExecutionResult.Fail("请在有协作权限的主会话中使用同伴工具。"));
        return turn.InvokeAsync(Descriptor.ToolId, JsonSerializer.SerializeToElement(args, Wire), context, ct);
    }
}

[Tool("hub_peek_peer", "查看同伴进度", "查看授权同伴的当前进度、最近工具或增量步骤，不读取对话历史。请勿轮询。",
    ToolCategory.Messaging, ToolPermissionLevel.Low, ToolSafetyFlags.ReadOnly,
    SubAgentExposure = SubAgentExposure.MainAgentOnly, CatalogPath = "消息/同伴协作")]
internal sealed class StudioPeekPeerTool : StudioPeerTool<PeekPeerArgs>;

[Tool("hub_steer_peer", "给同伴插话", "向同伴发送协作建议。排队只表示已受理，对方会在下一次推理或续聊时看到。不要重复发送。",
    ToolCategory.Messaging, ToolPermissionLevel.Low, SubAgentExposure = SubAgentExposure.MainAgentOnly,
    CatalogPath = "消息/同伴协作")]
internal sealed class StudioSteerPeerTool : StudioPeerTool<SteerPeerArgs>;
