using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>先按节点状态确定运行状态，仅失败时再核对实际选中的失败出口。</summary>
internal static class TaskPipelineStateMachine
{
    internal static TaskPipelineRunStatus Resolve(IReadOnlyCollection<PipelineNodeLifecycleStatus> nodeStatuses)
    {
        if (nodeStatuses.All(s => s is PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.Skipped))
            return TaskPipelineRunStatus.Completed;
        if (nodeStatuses.Any(s => s is PipelineNodeLifecycleStatus.Running or PipelineNodeLifecycleStatus.Ready
            or PipelineNodeLifecycleStatus.Claimed or PipelineNodeLifecycleStatus.Verifying or PipelineNodeLifecycleStatus.Deferred))
            return TaskPipelineRunStatus.Active;
        if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.AwaitingHumanInput))
            return TaskPipelineRunStatus.AwaitingHumanInput;
        if (nodeStatuses.Any(s => s is PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            return TaskPipelineRunStatus.AwaitingApproval;
        if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.Paused))
            return TaskPipelineRunStatus.Paused;
        if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.Failed))
            return TaskPipelineRunStatus.Failed;
        return TaskPipelineRunStatus.Active;
    }

    // 失败已被下游接管允许路由结束，任务就绪仍须通过各必需节点的检查。
    internal static bool IsFailureHandled(
        PipelineGraphDocument? def,
        IReadOnlyDictionary<string, PipelineNodeLifecycleStatus> nodeMap,
        IReadOnlySet<string> takenEdges)
    {
        return def is not null && nodeMap
                .Where(kv => kv.Value == PipelineNodeLifecycleStatus.Failed)
                .All(kv => def.Edges.Any(e =>
                    takenEdges.Contains(e.EdgeId) && e.FromNodeId == kv.Key
                    && string.Equals(e.EffectiveSourcePort, PipelineEdgeOutcomes.Failed, StringComparison.OrdinalIgnoreCase)
                    && nodeMap.TryGetValue(e.ToNodeId, out var ts)
                    && ts == PipelineNodeLifecycleStatus.Completed))
            && nodeMap.Values.All(s => s is PipelineNodeLifecycleStatus.Completed
                or PipelineNodeLifecycleStatus.Failed or PipelineNodeLifecycleStatus.Skipped);
    }
}
