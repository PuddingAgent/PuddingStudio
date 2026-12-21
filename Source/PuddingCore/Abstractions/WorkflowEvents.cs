namespace PuddingCode.Abstractions;

public static class WorkflowEvents
{
    // Reserved for typed, server-authenticated producers. Never forward to wildcard subscriptions.
    public static bool IsReceipt(string type) => type.Trim().ToLowerInvariant() is
        "task.updated" or "message.deliver" or "message.delivered" or "message.replied" or
        "message.dead_letter" or "workflow.node.result" or "gate.result" or "timer.timeout"
        || type.Trim().StartsWith("pipeline.", StringComparison.OrdinalIgnoreCase);
}
