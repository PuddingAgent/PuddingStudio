namespace PuddingCode.Tasks;

public sealed record TaskDagNode(string TaskId, WorkspaceTaskStatus Status, string? ParentTaskId = null,
    string? CurrentStageKey = null, string? CurrentStageStatus = null, string? WaitingReason = null,
    bool VerifiedArchive = false, bool AwaitsHuman = false)
{
    public bool Completed => Status == WorkspaceTaskStatus.Completed || Status == WorkspaceTaskStatus.Archived && VerifiedArchive;
    public bool Broken => !Completed && TaskStateMachine.IsTerminal(Status);
}

public sealed record TaskDagPosition(int WaveIndex, string DagState, string[] PredecessorIds, string[] SuccessorIds,
    string[] WaitingOnTaskIds, string[] BrokenByTaskIds, bool IsContainer, bool OnCriticalPath)
{
    public TaskDependencyEvaluationState DependencyState => BrokenByTaskIds.Length > 0
        ? TaskDependencyEvaluationState.Broken : WaitingOnTaskIds.Length > 0
        ? TaskDependencyEvaluationState.Waiting : TaskDependencyEvaluationState.Satisfied;
}

public sealed record TaskDagForkJoinDto(string ScopeType, string? ParentTaskId, string[] EntryTaskIds,
    string[] TerminalTaskIds, bool AllJoined, int CompletedLeafCount, int TotalLeafCount);

public sealed record TaskDagAnalysis(IReadOnlyDictionary<string, TaskDagPosition> Positions,
    string[] ReadyFrontier, string[] CriticalPath, TaskDagForkJoinDto ForkJoin);

/// <summary>Waves describe depth. Only the immediate incoming edges gate admission.</summary>
public static class TaskDagAnalyzer
{
    public static string[]? FindCyclePath(IEnumerable<TaskDependency> edges, string proposedPredecessor, string proposedSuccessor) =>
        FindCyclePaths(edges, [proposedPredecessor], proposedSuccessor).GetValueOrDefault(proposedPredecessor);

    // A candidate list shares one successor. Traverse its descendants once for the whole preflight.
    public static Dictionary<string, string[]> FindCyclePaths(IEnumerable<TaskDependency> edges,
        IEnumerable<string> proposedPredecessors, string proposedSuccessor)
    {
        var targets = proposedPredecessors.ToHashSet();
        var next = edges.ToLookup(e => e.PredecessorTaskId, e => e.SuccessorTaskId);
        var parent = new Dictionary<string, string?> { [proposedSuccessor] = null };
        var paths = new Dictionary<string, string[]>();
        var stack = new Stack<string>();
        stack.Push(proposedSuccessor);
        while (targets.Count > 0 && stack.TryPop(out var id))
        {
            if (targets.Remove(id))
            {
                var path = new List<string>();
                for (string? at = id; at != null; at = parent[at]) path.Add(at);
                path.Add(id);
                path.Reverse();
                paths.Add(id, path.ToArray());
            }
            foreach (var child in next[id])
                if (parent.TryAdd(child, id)) stack.Push(child);
        }
        return paths;
    }

    public static bool CanStart(string? stageKey, TaskDependencyEvaluationState state, bool allWaitingAllowResearch) =>
        state == TaskDependencyEvaluationState.Satisfied ||
        state == TaskDependencyEvaluationState.Waiting && stageKey == "research" && allWaitingAllowResearch;

    public static TaskDagAnalysis Analyze(IEnumerable<TaskDagNode> nodes, IEnumerable<TaskDependency> edges,
        string? scopeParentTaskId = null)
    {
        var all = nodes.ToDictionary(n => n.TaskId);
        var containers = all.Values.Select(n => n.ParentTaskId).OfType<string>().ToHashSet();
        var links = edges.ToArray();
        var incoming = links.ToLookup(e => e.SuccessorTaskId);
        var outgoing = links.ToLookup(e => e.PredecessorTaskId, e => e.SuccessorTaskId);
        var ids = all.Keys.Order(StringComparer.Ordinal).ToArray();
        var scope = ids.Where(id => scopeParentTaskId == null || all[id].ParentTaskId == scopeParentTaskId).ToHashSet();

        // External predecessors affect global depth but never count as children of a focused parent.
        var degree = ids.ToDictionary(id => id, id => incoming[id].Count(e => all.ContainsKey(e.PredecessorTaskId)));
        var depth = ids.ToDictionary(id => id, _ => 0);
        var distance = scope.ToDictionary(id => id, _ => 0);
        var previous = new Dictionary<string, string>();
        var queue = new Queue<string>(ids.Where(id => degree[id] == 0));
        var visited = 0;
        while (queue.TryDequeue(out var id))
        {
            visited++;
            foreach (var child in outgoing[id])
            {
                if (!all.ContainsKey(child)) continue;
                depth[child] = Math.Max(depth[child], depth[id] + 1);
                if (scope.Contains(id) && scope.Contains(child) && distance[child] <= distance[id])
                {
                    distance[child] = distance[id] + 1;
                    previous[child] = id;
                }
                if (--degree[child] == 0) queue.Enqueue(child);
            }
        }
        if (visited != ids.Length) throw new InvalidOperationException("task_dependency_cycle");
        var entries = scope.Where(id => !incoming[id].Any(e => scope.Contains(e.PredecessorTaskId))).ToArray();
        var terminals = scope.Where(id => !outgoing[id].Any(scope.Contains)).ToArray();
        var path = new List<string>();
        for (var at = terminals.MaxBy(id => distance[id]); at != null; at = previous.GetValueOrDefault(at))
            path.Add(at);
        path.Reverse();
        var critical = path.ToHashSet();

        var positions = new Dictionary<string, TaskDagPosition>();
        var ready = new List<string>();
        foreach (var id in ids)
        {
            var node = all[id];
            var broken = new List<string>();
            var waiting = new List<string>();
            var early = true;
            foreach (var edge in incoming[id])
            {
                var pred = edge.PredecessorTaskId;
                if (!all.TryGetValue(pred, out var source) || source.Broken) broken.Add(pred);
                else if (!source.Completed)
                {
                    waiting.Add(pred);
                    early &= edge.AllowEarlyResearch;
                }
            }
            var container = containers.Contains(id);
            var gate = broken.Count > 0 ? TaskDependencyEvaluationState.Broken : waiting.Count > 0
                ? TaskDependencyEvaluationState.Waiting : TaskDependencyEvaluationState.Satisfied;
            var state = node switch
            {
                { Completed: true } => "completed",
                { Broken: true } => "terminal_other",
                { CurrentStageStatus: "running" } or { Status: WorkspaceTaskStatus.InProgress
                    or WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.Reserved } => "running",
                _ when broken.Count > 0 => "dependency_broken",
                _ when !CanStart(node.CurrentStageKey ?? "research", gate, early) => "waiting_dependency",
                { AwaitsHuman: true } or { CurrentStageStatus: "waiting_human" or "blocked" or "verifying" }
                    or { Status: WorkspaceTaskStatus.Blocked or WorkspaceTaskStatus.NeedsReview } => "waiting_human",
                { WaitingReason: "write_scope_conflict" or "stage.write_scope_conflict" or "stage.agent_busy"
                    or "waiting_for_matching_tier_agent" or "stage_limit" } or { Status: WorkspaceTaskStatus.Deferred }
                    => "waiting_resource",
                _ => "ready"
            };
            if (scope.Contains(id) && !container && state is "ready" or "waiting_resource") ready.Add(id);
            positions[id] = new(depth[id], state, incoming[id].Select(e => e.PredecessorTaskId).ToArray(),
                outgoing[id].ToArray(), waiting.ToArray(), broken.ToArray(), container, critical.Contains(id));
        }
        var members = scope.Select(id => all[id]).Where(n => n.Status != WorkspaceTaskStatus.Cancelled).ToArray();
        var leaves = terminals.Select(id => all[id]).Where(n => n.Status != WorkspaceTaskStatus.Cancelled).ToArray();
        return new(positions, ready.ToArray(), path.ToArray(), new(scopeParentTaskId == null ? "workspace" : "parent_task",
            scopeParentTaskId, entries, terminals, members.Length > 0 && members.All(n => n.Completed),
            leaves.Count(n => n.Completed), leaves.Length));
    }
}
