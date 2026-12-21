using System.Security.Cryptography;
using System.Text.Json;

namespace PuddingChatScope;

public enum SessionScope { ResidentMain, TaskBound }
public enum ChatOperation { Open, Create, History, Subscribe, Submit, Approve, Steer, Cancel }
public enum ChatGrant { None, Read, Write }

public sealed record ScopedSessionKey(
    string WorkspaceId, string OwnerUserId, SessionScope Scope, string AgentId, string? TaskId = null)
{
    public bool IsValid => Valid(WorkspaceId) && Valid(OwnerUserId) && Valid(AgentId)
        && (Scope == SessionScope.ResidentMain ? TaskId is null : Scope == SessionScope.TaskBound && Valid(TaskId));

    private static bool Valid(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id == id.Trim() && id is not ("." or "..")
        && id.IndexOfAny(['/', '\\', ':', '\0']) < 0;

    // One canonical, filesystem-safe name per tuple. The record itself stores the full
    // tuple and must match on every read. This ID is a locator, never an authorization.
    public string TaskSessionId()
    {
        if (!IsValid || Scope != SessionScope.TaskBound) throw new InvalidOperationException("Invalid task chat key.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { WorkspaceId, OwnerUserId, TaskId, AgentId });
        return "tchat-" + Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 24));
    }

    public static bool IsTaskSession(string? id) => id?.StartsWith("tchat-", StringComparison.OrdinalIgnoreCase) == true;
}

public sealed record ChatAgent(string AgentId, string Lifecycle, string? BoundTaskId,
    DateTimeOffset? ReclaimedAtUtc, bool Enabled, bool Frozen)
{
    public bool IsResident => Lifecycle == "Resident" && BoundTaskId is null && ReclaimedAtUtc is null;
    public bool IsBoundTo(string? taskId) =>
        Lifecycle == "TaskBound" && !string.IsNullOrWhiteSpace(taskId) && BoundTaskId == taskId;

    public bool Visible(string? taskId) => taskId is null ? IsResident :
        IsBoundTo(taskId) && ReclaimedAtUtc is null && Enabled && !Frozen;

    public bool Allows(ScopedSessionKey key, ChatGrant grant, ChatOperation operation)
    {
        if (!key.IsValid || key.AgentId != AgentId || grant is not (ChatGrant.Read or ChatGrant.Write)
            || !(IsResident || IsBoundTo(key.TaskId))) return false;
        if (operation is ChatOperation.Open or ChatOperation.History) return true;
        if (!Enabled || Frozen || ReclaimedAtUtc is not null) return false;
        return operation == ChatOperation.Subscribe || (grant == ChatGrant.Write &&
            operation is ChatOperation.Create or ChatOperation.Submit or ChatOperation.Approve
                or ChatOperation.Steer or ChatOperation.Cancel);
    }
}
