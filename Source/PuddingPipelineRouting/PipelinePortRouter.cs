using PuddingPipelineDsl;

namespace PuddingPipelineRouting;

public enum PipelineEdgeDecision { Taken, Pruned, Retry, Exhausted }

public sealed record PipelineRoutePlan(
    IReadOnlyDictionary<string, PipelineEdgeDecision> EdgeDecisions,
    IReadOnlyList<string> ReadyNodes,
    IReadOnlyList<string> SkippedNodes,
    IReadOnlyList<string> RetryTargets,
    IReadOnlyList<string> ResetNodes,
    IReadOnlyList<string> ExhaustedEdges);

/// <summary>Plans one node settlement against the current attempts' edge decisions.
/// The caller commits the plan and the node result together, guarded by the source attempt.</summary>
public sealed class PipelinePortRouter
{
    private readonly ILookup<string, PipelineEdgeSpec> outgoing;
    private readonly ILookup<string, PipelineEdgeSpec> incoming;
    private readonly HashSet<string> nodeIds;
    private readonly HashSet<string> workflowNodes;

    public PipelinePortRouter(PipelineGraphDocument document)
    {
        nodeIds = document.Nodes.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        workflowNodes = document.Nodes.Where(n => string.Equals(n.Kind, PipelineNodeKinds.Workflow, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        outgoing = document.Edges.ToLookup(e => e.FromNodeId, StringComparer.Ordinal);
        incoming = document.Edges.Where(e => !PipelinePortCatalog.IsLoopbackCapableEdge(e))
            .ToLookup(e => e.ToNodeId, StringComparer.Ordinal);
    }

    public bool IsEntry(string nodeId) => nodeIds.Contains(nodeId) && !incoming.Contains(nodeId);

    public PipelineRoutePlan Settle(string nodeId, string firedPort,
        IReadOnlyDictionary<string, PipelineEdgeDecision> currentDecisions,
        IReadOnlySet<string> pendingNodes, IReadOnlyDictionary<string, int> retriesUsed)
    {
        if (!nodeIds.Contains(nodeId)) throw new ArgumentException($"Unknown node '{nodeId}'.", nameof(nodeId));
        ArgumentException.ThrowIfNullOrWhiteSpace(firedPort);
        var changes = new Dictionary<string, PipelineEdgeDecision>(StringComparer.Ordinal);
        var retryTargets = new HashSet<string>(StringComparer.Ordinal);
        var exhausted = new List<string>();
        var targets = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        void Recheck(string id)
        {
            if (queued.Add(id)) targets.Enqueue(id);
        }

        // Decide every exit of the source before considering any join, including parallel edges.
        foreach (var edge in outgoing[nodeId])
        {
            var matched = string.Equals(edge.EffectiveSourcePort, firedPort, StringComparison.OrdinalIgnoreCase);
            if (currentDecisions.TryGetValue(edge.EdgeId, out var settled))
            {
                if (matched == (settled == PipelineEdgeDecision.Pruned))
                    throw new InvalidOperationException($"Conflicting settlement for edge '{edge.EdgeId}'.");
                if (settled == PipelineEdgeDecision.Exhausted) exhausted.Add(edge.EdgeId);
                continue;
            }

            var decision = matched ? PipelineEdgeDecision.Taken : PipelineEdgeDecision.Pruned;
            if (PipelinePortCatalog.IsLoopbackCapableEdge(edge))
            {
                if (matched && retriesUsed.GetValueOrDefault(edge.EdgeId) >= edge.MaxRetries)
                {
                    exhausted.Add(edge.EdgeId);
                    decision = PipelineEdgeDecision.Exhausted;
                }
                else if (matched)
                {
                    retryTargets.Add(edge.ToNodeId);
                    decision = PipelineEdgeDecision.Retry;
                }
            }
            else
                Recheck(edge.ToNodeId);
            changes.Add(edge.EdgeId, decision);
        }

        // Exhaustion suspends the transition as a whole. No peer exit may start a new attempt.
        if (exhausted.Count > 0)
            return new(changes.Where(p => p.Value == PipelineEdgeDecision.Exhausted).ToDictionary(), [], [], [], [], exhausted);

        var reset = ForwardClosure(retryTargets);
        var ready = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        while (targets.TryDequeue(out var target))
        {
            queued.Remove(target);
            if (!pendingNodes.Contains(target) || reset.Contains(target) || skipped.Contains(target) || ready.Contains(target))
                continue;

            bool allDecided = true, anyTaken = false;
            foreach (var edge in incoming[target])
            {
                if (!changes.TryGetValue(edge.EdgeId, out var decision) && !currentDecisions.TryGetValue(edge.EdgeId, out decision))
                {
                    allDecided = false;
                    break;
                }
                anyTaken |= decision == PipelineEdgeDecision.Taken;
            }
            if (!allDecided) continue;
            // 子工作流汇合点需要每个前置节点交付。来自同一节点的不同端口仍是可替代的出口。
            if (anyTaken && workflowNodes.Contains(target))
                anyTaken = incoming[target].GroupBy(e => e.FromNodeId).All(group => group.Any(edge =>
                    (changes.TryGetValue(edge.EdgeId, out var decision) ? decision : currentDecisions[edge.EdgeId])
                    == PipelineEdgeDecision.Taken));
            if (anyTaken)
                ready.Add(target);
            else
            {
                skipped.Add(target);
                foreach (var edge in outgoing[target])
                {
                    changes.Add(edge.EdgeId, PipelineEdgeDecision.Pruned);
                    if (!PipelinePortCatalog.IsLoopbackCapableEdge(edge)) Recheck(edge.ToNodeId);
                }
            }
        }
        return new(changes, ready.ToArray(), skipped.ToArray(), retryTargets.ToArray(), reset.ToArray(), []);
    }

    /// <summary>Nodes whose attempts must be renewed by rollback or a selected loop.</summary>
    public IReadOnlySet<string> ForwardClosure(IEnumerable<string> targets)
    {
        var reset = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(targets);
        while (queue.TryDequeue(out var id))
        {
            if (!reset.Add(id)) continue;
            foreach (var edge in outgoing[id])
                if (!PipelinePortCatalog.IsLoopbackCapableEdge(edge)) queue.Enqueue(edge.ToNodeId);
        }
        return reset;
    }
}
