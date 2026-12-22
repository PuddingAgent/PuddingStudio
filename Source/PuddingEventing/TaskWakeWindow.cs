namespace PuddingEventing;

/// <summary>Committed facts for the direct children of one task, in stream sequence order.</summary>
public sealed record TaskWakeFact(long Sequence, long OccurredAtMs, string TaskId, string Kind,
    string? Reason, string ActorId, int Depth);

/// <summary>A pending window holds the cursor. A nonempty digest may be acknowledged only with turn acceptance.</summary>
public sealed record TaskWakePlan(long Cursor, long? DueAtMs, TaskWakeFact[] Items);

public static class TaskWakeWindow
{
    public static TaskWakePlan Plan(IEnumerable<TaskWakeFact> facts, string owner, long cursor, long nowMs,
        int windowMs, int maxDepth, bool allFinished)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowMs);
        long? due = null;
        var through = cursor;
        var items = new List<TaskWakeFact>();
        var laterCompletion = false;
        var pastWindow = false;
        foreach (var fact in facts)
        {
            if (fact.Sequence <= cursor) continue;
            // Never cross back into a closed prefix if producers' wall clocks move backwards.
            pastWindow |= due != null && fact.OccurredAtMs >= due;
            if (pastWindow)
            {
                // A current snapshot of completed children must not turn every old window into a summary.
                laterCompletion |= IsCompletion(fact);
                continue;
            }
            through = fact.Sequence;
            if (fact.ActorId == owner || fact.Depth >= maxDepth) continue;
            if (!IsCompletion(fact) && !NeedsAttention(fact)) continue;
            due ??= checked(fact.OccurredAtMs + windowMs);
            items.Add(fact);
        }

        if (due > nowMs) return new(cursor, due, []);
        if ((!allFinished || laterCompletion) && !items.Any(NeedsAttention)) return new(through, null, []);
        return new(through, null, items.ToArray());
    }

    private static bool IsCompletion(TaskWakeFact fact) => fact.Kind is "task.completed" or "task.closed";

    private static bool NeedsAttention(TaskWakeFact fact) =>
        fact.Kind is "gate.needs_human_choice" or "task.failed" ||
        fact.Kind == "task.blocked" && fact.Reason is "needs_input" or "needs_user";
}
