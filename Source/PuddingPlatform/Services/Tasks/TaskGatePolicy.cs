using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

// Host configuration only. No paths, test filters, approval identities or images from delivery text.
public sealed class TaskGateOptions
{
    public TaskGatePolicy[] Cards { get; set; } = [];
    public string[] WorkflowCapabilities { get; set; } = [];
    public int PipelineWorkers { get; set; } = 8;
    public int ParallelismPerWorkspace { get; set; } = 2;

    // 验收只接受配置中的作者。与验收端一致，重复配置只阻止该卡启动。
    internal bool TryResolveCard(string workspace, string taskId, out TaskGatePolicy? policy)
    {
        policy = null;
        foreach (var card in Cards)
        {
            if (card.WorkspaceId != workspace || card.TaskId != taskId) continue;
            if (policy != null) return false;
            policy = card;
        }
        return true;
    }
}

// Opt-in, host-only. No authority or model route is taken from node output or delivery metadata.
public sealed class WorkflowRelay
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PuddingPipelineDsl.PipelineExecutorPool? ExecutorPool { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PuddingPipelineDsl.PipelineExecutorPool? VerifierPool { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MergeBranch { get; set; }
    public string PlannerId { get; set; } = "";
    public string WriterProvider { get; set; } = "";
    public string WriterModel { get; set; } = "";
    public string[] TaskCapabilities { get; set; } = [];
    public Dictionary<string, string[]> ExecutorCapabilities { get; set; } = new(StringComparer.Ordinal);
    public int TimeoutSeconds { get; set; } = 900;
}

public sealed class TaskWorkflowLimits
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowRelay? Relay { get; set; }
    public int MaxRounds { get; set; } = 3;
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset Deadline { get; set; }
    public decimal MaxCost { get; set; } = 3;
    public decimal CostPerRound { get; set; } = 1;
}

public sealed class TaskGatePolicy
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaskWorkflowLimits? Workflow { get; set; }
    public string WorkspaceId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string AuthorId { get; set; } = "";
    // Optional operator of the configured CLI author. Never inferred from the post.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PostAgentActorId { get; set; }
    public string Worktree { get; set; } = "";
    public string BaseCommit { get; set; } = "";
    public string Image { get; set; } = "";
    public string ReviewerAgentId { get; set; } = "";
    public string ReviewActorId { get; set; } = "";
    public string BudgetAccountId { get; set; } = "";
    public string? ApproverId { get; set; }
    public TaskGateDefinition[] Checks { get; set; } = [];

    internal string Hash => GateJson.Hash(GateJson.Serialize(this));

    internal void Validate()
    {
        if (!Path.IsPathFullyQualified(Worktree) || !Regex.IsMatch(BaseCommit, @"\A[0-9a-f]{40}\z") ||
            !Regex.IsMatch(Image, @"\A[a-z0-9][a-z0-9./_-]*@sha256:[a-f0-9]{64}\z") ||
            new[] { WorkspaceId, TaskId, AuthorId, ReviewerAgentId, ReviewActorId, BudgetAccountId }
                .Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 128) ||
            AuthorId == ReviewerAgentId || AuthorId == ReviewActorId ||
            PostAgentActorId != null && (string.IsNullOrWhiteSpace(PostAgentActorId) || PostAgentActorId.Length > 128 ||
                PostAgentActorId == AuthorId || PostAgentActorId == ReviewerAgentId ||
                PostAgentActorId == ReviewActorId || PostAgentActorId == ApproverId) ||
            ApproverId != null && (string.IsNullOrWhiteSpace(ApproverId) || ApproverId == AuthorId ||
                ApproverId == ReviewActorId || ApproverId == ReviewerAgentId) ||
            Checks.Length == 0 || Checks.Select(x => x.Id).Distinct().Count() != Checks.Length)
            throw new GateIssue("invalid_policy");
        if (Workflow is { } w && (w.MaxRounds is < 1 or > 100 || w.MaxAttempts is < 1 or > 100 ||
            w.CostPerRound <= 0 || w.MaxCost < w.CostPerRound || w.Deadline == default))
            throw new GateIssue("invalid_workflow_limits");
        if (Workflow?.Relay is { } relay && (string.IsNullOrWhiteSpace(relay.PlannerId) ||
            relay.PlannerId.Length > 128 || relay.PlannerId == AuthorId || relay.PlannerId == ReviewerAgentId ||
            relay.PlannerId == ReviewActorId ||
            relay.MergeBranch is { } branch && (relay.VerifierPool == null || !TaskGateDefinition.SafePath(branch) ||
                !Regex.IsMatch(branch, @"\A[a-zA-Z0-9_][a-zA-Z0-9_./-]{0,120}\z") || branch.Contains("..", StringComparison.Ordinal)) ||
            relay.VerifierPool != null && (relay.ExecutorPool == null || relay.VerifierPool is not { IsValid: true, RoleTag: "verifier" }) ||
            (relay.ExecutorPool == null ? string.IsNullOrWhiteSpace(relay.WriterProvider) || string.IsNullOrWhiteSpace(relay.WriterModel)
                : relay.ExecutorPool is not { IsValid: true, RoleTag: "coder" }) || relay.TimeoutSeconds is < 1 or > 86400))
            throw new GateIssue("invalid_relay_executor");
        foreach (var check in Checks) check.Validate();
    }
}

public sealed class TaskGateDefinition
{
    public string Id { get; set; } = "";
    public string[] Paths { get; set; } = [];
    public string Project { get; set; } = "";
    public string[] Tests { get; set; } = [];
    public TaskGateMutation? Mutation { get; set; }

    internal void Validate()
    {
        if (!Regex.IsMatch(Id, @"\A[a-zA-Z0-9_-]{1,48}\z") || !SafePath(Project) ||
            !Project.EndsWith(".csproj", StringComparison.Ordinal) || Paths.Length == 0 ||
            Paths.Any(p => !SafePath(p.TrimEnd('/'))) || Tests.Length == 0 ||
            Tests.Any(t => !Regex.IsMatch(t, @"\A[a-zA-Z_][a-zA-Z0-9_.]+\z")) ||
            Tests.Distinct().Count() != Tests.Length ||
            Mutation is { } m && (!SafePath(m.File) || string.IsNullOrWhiteSpace(m.Before) || m.Before == m.After ||
                !Tests.Contains(m.Test) || string.IsNullOrWhiteSpace(m.Assertion)))
            throw new GateIssue("invalid_check");
    }

    internal static bool SafePath(string path) => path.Length > 0 && !path.Contains('\\') && !path.Contains(':') &&
        !path.Any(char.IsControl) && path.Split('/').All(x => x is not ("" or "." or "..") &&
            !x.Equals(".git", StringComparison.OrdinalIgnoreCase) && x.TrimEnd(' ', '.') == x);

    internal bool Matches(string file) => Paths.Any(p => p.EndsWith('/') ? file.StartsWith(p, StringComparison.Ordinal) : file == p);
}

public sealed class TaskGateMutation
{
    public string File { get; set; } = "";
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public string Test { get; set; } = "";
    public string Assertion { get; set; } = "";
}

internal static class GateJson
{
    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
    internal static T Read<T>(string data) => JsonSerializer.Deserialize<T>(data, JsonSerializerOptions.Web)
        ?? throw new GateIssue("invalid_evidence");
    internal static string Hash(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
}

internal sealed class GateIssue(string code, bool repair = false, string? detail = null) : Exception(code)
{
    internal bool Repair => repair;
    internal string? Detail => detail;
}

internal sealed record TaskGateLease(string Id, string Workspace, string TaskId, string? Assignment, string Source, string Initiator,
    long Revision, string Contract, string Submission, string Required, int Attempt, long Generation, string Owner,
    DateTimeOffset Deadline)
{
    internal string JobId => $"gate-{Id}-{Attempt}";
    internal ReviewLogicalKey Key(TaskGateSnapshot snapshot, string reports) => new(Workspace, TaskId, null,
        Revision, Attempt, Id, Contract, GateJson.Hash(GateJson.Serialize(snapshot) + reports), snapshot.Policy.Hash);
}

internal sealed record TaskGateSnapshot(string Title, string[] Requirements, string Commit, string[] Files,
    string Diff, TaskGatePolicy Policy, string[] Selected, string? ExecutionId, long? ReservationFence = null);
internal sealed record TaskGateTest(int ExitCode, int Executed, int Passed, int Failed, string TrxHash, string[] Targets,
    string[]? FailedTargets = null);
internal sealed record TaskGateReport(string CheckId, string DefinitionHash, DateTimeOffset Started,
    DateTimeOffset Finished, TaskGateTest Baseline, TaskGateTest? Mutation, string? Failure);
