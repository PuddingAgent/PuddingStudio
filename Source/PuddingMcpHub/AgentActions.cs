using System.Text.RegularExpressions;
using PuddingAgentHub.Contracts;

namespace PuddingMcpHub;

// agentId is reserved for the authenticated caller on both transports.
public abstract record AgentAction : HubAction
{
    // Also apply this to pre-existing free text before projecting it into a management response.
    private static readonly Regex Credential = new(
        @"pdm_|bearer\s+|(?:api[_-]?key|token|password|secret)\s*[""']?\s*[:=]|\bsk-[\w-]{8,}|eyJ[\w-]+\.[\w-]+\.",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool IsSensitive(string? value) => value != null && Credential.IsMatch(value);

    internal void Validate()
    {
        static bool Text(string s, int max) =>
            !string.IsNullOrWhiteSpace(s) && s.Length <= max && !IsSensitive(s);
        static bool Key(string s, int max = 128) => Text(s, max) && s is not ("." or "..") &&
            s.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-');
        static bool TaskKey(string? s) => s == null || s.Length == 32 && s.All(char.IsAsciiHexDigit);
        static bool Profile(string? name, string? description, string? provider, string? model) =>
            (name == null || Text(name, 64) && !name.Any(char.IsControl)) &&
            (description == null || description.Length <= 4096 && !IsSensitive(description)) &&
            (provider == null || Key(provider)) &&
            (model == null || Text(model, 128) && Regex.IsMatch(model, @"\A[a-zA-Z0-9_][a-zA-Z0-9_./:+-]*\z"));

        if (this is AgentWrite write && (!Text(write.OperationId, 256) || write.OperationId.Any(char.IsControl)))
            throw new HubException(HubError.InvalidRequest);
        var valid = this switch
        {
            ListAgents list => TaskKey(list.TaskId),
            CreateAgent create => create.DisplayName != null && create.Type is "api" or "cli" && TaskKey(create.TaskId) &&
                (create.TemplateId == null || Key(create.TemplateId)) &&
                Profile(create.DisplayName, create.Description, create.ProviderId, create.ModelId),
            UpdateAgent update => Key(update.TargetAgentId) &&
                (update.DisplayName != null || update.Description != null || update.ProviderId != null ||
                 update.ModelId != null || update.AllowManage != null) &&
                Profile(update.DisplayName, update.Description, update.ProviderId, update.ModelId),
            SetAgentState state => Key(state.TargetAgentId) && Text(state.Reason, 512) &&
                state.State is "pause" or "resume" or "freeze" or "unfreeze",
            ReclaimAgent reclaim => Key(reclaim.TargetAgentId) && Text(reclaim.Reason, 512),
            _ => false
        };
        if (!valid) throw new HubException(HubError.InvalidRequest);
    }
}

public sealed record ListAgents(string? TaskId = null) : AgentAction;
public abstract record AgentWrite(string OperationId) : AgentAction;
public sealed record CreateAgent(string DisplayName, string OperationId, string Type = "api", string? TaskId = null,
    string? TemplateId = null, string? ProviderId = null, string? ModelId = null, string? Description = null,
    bool AllowManage = false) : AgentWrite(OperationId);
public sealed record UpdateAgent(string TargetAgentId, string OperationId, string? DisplayName = null,
    string? Description = null, string? ProviderId = null, string? ModelId = null, bool? AllowManage = null)
    : AgentWrite(OperationId);
public sealed record SetAgentState(string TargetAgentId, string State, string Reason, string OperationId)
    : AgentWrite(OperationId);
public sealed record ReclaimAgent(string TargetAgentId, string OperationId, string Reason = "回收任务队员")
    : AgentWrite(OperationId);

public sealed record HubAgentView(string AgentId, string DisplayName, string Lifecycle, string? TaskId,
    string Type, string? TemplateId, string? ProviderId, string? ModelId, string? Description, string? Role,
    bool AllowManage, bool IsEnabled, bool IsFrozen, DateTimeOffset? ReclaimedAtUtc)
{
    public string Status => ReclaimedAtUtc != null ? "reclaimed" : IsFrozen ? "frozen" : IsEnabled ? "active" : "paused";
}
