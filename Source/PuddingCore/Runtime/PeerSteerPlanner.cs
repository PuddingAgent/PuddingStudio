using System.Text;
using System.Text.Json;
using PuddingCode.Tools;

namespace PuddingCode.Runtime;

public interface IPeerTurn
{
    Task<ToolExecutionResult> InvokeAsync(string method, JsonElement arguments, ToolExecutionContext caller, CancellationToken ct);
}

public sealed record PeerSteerTarget(string WorkspaceId, string AgentId, string? SessionId, string? TurnId,
    string RuntimeKind, bool HasLiveToolChannel);

public static class PeerSteerPlanner
{
    public const int PeerPriority = 80;
    public const int ParentPriority = 150;
    public const int HumanPriority = 200;

    public static string Plan(PeerSteerTarget target, string? message, string mode, IReadOnlyList<string>? artifacts)
    {
        if (mode != "soft" || string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > 2048 ||
            string.IsNullOrWhiteSpace(target.WorkspaceId) || string.IsNullOrWhiteSpace(target.AgentId) ||
            artifacts is { Count: > 8 } || artifacts?.Any(a => string.IsNullOrWhiteSpace(a) ||
                Encoding.UTF8.GetByteCount(a) > 256 || a.Any(char.IsControl)) == true)
            return "rejected_by_policy";
        var running = !string.IsNullOrWhiteSpace(target.SessionId) && !string.IsNullOrWhiteSpace(target.TurnId);
        if (target.RuntimeKind == "api") return running ? "queued_for_next_round" : "not_running";
        if (target.RuntimeKind.StartsWith("cli:", StringComparison.Ordinal) && target.RuntimeKind.Length > 4)
            return running && target.HasLiveToolChannel ? "queued_for_tool_piggyback" : "queued_in_inbox";
        return "rejected_by_policy";
    }
}
