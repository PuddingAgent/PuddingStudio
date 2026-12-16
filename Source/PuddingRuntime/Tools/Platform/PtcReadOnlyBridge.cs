using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pudding.Ptc;
using PuddingCode.Agents;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

// Held by the caller until all child calls and their audit commits have drained.
// Only a pre-approved, immutable sample may implement this contract. No default workspace fallback.
internal interface IPtcReadScope
{
    string Root { get; }
    bool Includes(string relativePath, bool directory);
    bool CanRelease(string relativePath, string text);
    ValueTask RecordAsync(PtcReadEvent item, CancellationToken ct);
}

internal sealed record PtcReadEvent(string RunId, string RootCallId, string ChildCallId, int Ordinal,
    string Tool, string Phase, PtcStatus? Status);

// One account per dispatch. Its owner serializes programs, as in the existing tool loop.
internal sealed record PtcReadDispatch(PtcBudget Budget, FailedToolCallTracker Failures,
    IDictionary<string, int> Repeats, int MaxSameToolRepeat)
{
    // Both pilot schemas are flat. Reordering JSON keys cannot bypass the repeat limit.
    internal static string Key(PtcCall call) => call.Name + "|" + JsonSerializer.Serialize(
        call.Arguments.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => p.Value));

    internal void Admit(PtcCall call)
    {
        var key = Key(call);
        Repeats.TryGetValue(key, out int count);
        if (count >= MaxSameToolRepeat || Failures.TryCreateBlockedResult(key, out _))
            throw new PtcRejection(PtcStatus.Denied);
        Repeats[key] = count + 1;
    }
}

/// <summary>Serial handoff to the real invocation pipeline. This is not a registered model tool.</summary>
public sealed class PtcReadOnlyBridge(IToolInvocationService invocations, IPuddingToolRegistry registry,
    IAgentWorkspaceGuard? guard = null)
{
    private readonly PtcRunner _runner = new(Path.Combine(AppContext.BaseDirectory, "ptc", "win-x64"));

    internal static readonly PtcCatalog Catalog = new([
        new("list_dir", PtcType.Object(new("path", PtcType.Text), new("pattern", PtcType.Text, true),
                new("max_entries", PtcType.Integer)),
            PtcType.Object(new("entries", PtcType.List(PtcType.Object(new("path", PtcType.Text),
                new("type", PtcType.Text)))), new("truncated", PtcType.Boolean))),
        new("file_read", PtcType.Object(new("path", PtcType.Text), new("head_lines", PtcType.Integer, true),
                new("offset_lines", PtcType.Integer, true), new("limit_lines", PtcType.Integer, true)),
            PtcType.Object(new("text", PtcType.Text), new("completeness", PtcType.Text)))
    ]);

    // Internal until the model presenter, persistent audit and production snapshot provider are all available.
    internal async Task<PtcResult> RunAsync(ToolInvocationRequest parent, MessageOrigin origin, IPtcReadScope scope,
        string code, PtcReadDispatch dispatch, CancellationToken ct)
    {
        if (guard is null || invocations is not ToolInvocationService facade ||
            !facade.SupportsBoundCalls(registry, guard) || parent.ToolName != "run_code" ||
            parent.ExecutionIdentity is not { Kind: RuntimeExecutionKind.ConversationTurn } identity ||
            string.IsNullOrWhiteSpace(identity.RunId) || string.IsNullOrWhiteSpace(parent.AgentInstanceId) ||
            !origin.AllowsToolInvocation(parent.ToolName) || parent.CapabilityPolicy is null ||
            parent.WorkingDirectory != scope.Root || !Path.IsPathFullyQualified(scope.Root) ||
            !guard.CanExecuteTool(parent.AgentInstanceId, parent.ToolName).Allowed ||
            parent.DiscoverableToolIds is not { } visible || !Catalog.Names.All(visible.Contains))
            return Denied();

        var context = new ToolExecutionContext
        {
            SessionId = parent.SessionId, WorkspaceId = parent.WorkspaceId, WorkingDirectory = scope.Root,
            AgentInstanceId = parent.AgentInstanceId, AgentTemplateId = parent.AgentTemplateId,
            ConfigurationAgentInstanceId = parent.ConfigurationAgentInstanceId,
            CapabilityPolicy = parent.CapabilityPolicy, ExecutionIdentity = identity, Trace = parent.Trace
        };
        var allowed = registry.ListAvailable(parent.CapabilityPolicy, context).Select(d => d.ToolId)
            .ToHashSet(StringComparer.Ordinal);
        if (!Catalog.Names.All(allowed.Contains) || registry.GetTool("file_read", context) is not FileReadTool read ||
            registry.GetTool("list_dir", context) is not ListDirectoryTool list)
            return Denied();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, parent.ExecutionResources?.Cancellation ?? default);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        if (parent.ExecutionDeadlineUtc is { } outer && outer < deadline) deadline = outer;
        if (parent.ExecutionResources is { } resources && resources.Deadline < deadline) deadline = resources.Deadline;
        var request = parent with
        {
            ExecutionDeadlineUtc = deadline, DiscoverableToolIds = Catalog.Names.ToFrozenSet(StringComparer.Ordinal)
        };
        var host = new PtcReadHost(facade, guard, request, origin, scope, dispatch, list, read);
        var program = new PtcProgram(parent.ToolCallId, code, Catalog, dispatch.Budget, deadline, new(Parallelism: 1));
        var result = await _runner.RunAsync(program, host, stop.Token);
        // The serial ticket includes admission. A ticket reaching a firewall wait has no tool body.
        return result with { Started = host.Started, PeakConcurrency = host.Started == 0 ? 0 : 1 };

        static PtcResult Denied() => new(PtcStatus.Denied, [], false, 0, 0, 0, 0);
    }
}

internal sealed class PtcReadHost(ToolInvocationService facade, IAgentWorkspaceGuard guard,
    ToolInvocationRequest parent, MessageOrigin origin, IPtcReadScope scope,
    PtcReadDispatch dispatch, ListDirectoryTool list, FileReadTool read) : IPtcCallHost
{
    public int Started { get; private set; }
    private SkillResult? _pendingResult;
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 8
    };

    private static string ChildId(PtcCall call) => new ToolCallId(call.Id.ToString("N")).Value;

    private ValueTask RecordAsync(PtcCall call, string phase, PtcStatus? status, CancellationToken ct) =>
        scope.RecordAsync(new(parent.ExecutionIdentity!.RunId, parent.ToolCallId, ChildId(call), call.Ordinal,
            call.Name is "list_dir" or "file_read" ? call.Name : "unknown", phase, status), ct);

    public ValueTask AcceptedAsync(PtcCall call, CancellationToken ct) => RecordAsync(call, "accepted", null, ct);
    public ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct)
    {
        if (reply.Status is PtcStatus.Ok or PtcStatus.Failed && _pendingResult is { } actual)
            dispatch.Failures.Observe(PtcReadDispatch.Key(call), actual);
        _pendingResult = null;
        return RecordAsync(call, "terminal", reply.Status, ct);
    }

    public ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var args = call.Arguments;
        var path = args.GetProperty("path").GetString()!;
        bool directory = call.Name == "list_dir";
        if (!origin.AllowsToolInvocation(call.Name) || !Allowed(path, directory))
            throw new PtcRejection(PtcStatus.Denied);
        long? Number(string key) => args.TryGetProperty(key, out var n) ? n.GetInt64() : null;
        if (directory)
        {
            if (Number("max_entries") is not (>= 1 and <= 64) ||
                args.TryGetProperty("pattern", out var pattern) &&
                !Regex.IsMatch(pattern.GetString()!, @"\A[A-Za-z0-9*?_.-]{1,64}\z"))
                throw new PtcRejection(PtcStatus.InvalidArguments);
        }
        else
        {
            var head = Number("head_lines");
            var offset = Number("offset_lines");
            var limit = Number("limit_lines");
            if (head.HasValue ? head is < 1 or > 400 || offset.HasValue || limit.HasValue
                : offset is not (>= 0 and <= int.MaxValue - 400) || limit is not (>= 1 and <= 400))
                throw new PtcRejection(PtcStatus.InvalidArguments);
        }

        dispatch.Admit(call);
        var request = parent with
        {
            ToolName = call.Name, ToolCallId = ChildId(call),
            ArgumentsJson = ToolArgumentPolicy.ForDispatch(args.GetRawText()),
            ExecutionIdentity = parent.ExecutionIdentity! with { ToolCallId = ChildId(call) }
        };
        var binding = new ToolExecutionBinding(directory ? list : read, async (context, token) =>
        {
            if (!Allowed(path, directory) || context.ToolCallId != request.ToolCallId ||
                context.ExecutionIdentity?.RunId != parent.ExecutionIdentity!.RunId ||
                context.PermissionEvidence?.IsAllowed != true) throw new PtcRejection(PtcStatus.Denied);
            await RecordAsync(call, "started", null, token);
            Started++;
        });
        return ValueTask.FromResult<IPtcTicket>(new ReadTicket(async token =>
        {
            var result = await facade.InvokeCoreAsync(request, binding, token);
            token.ThrowIfCancellationRequested();
            if (result.ToolCallId != request.ToolCallId || result.ToolName != call.Name ||
                result.DelegatedUsage is not null || result.ToolContentParts is { Count: > 0 })
                return new(PtcStatus.InvalidResult);
            if (result.Status == ToolResultStatuses.HumanDecisionRequired) return new(PtcStatus.HumanDecisionRequired);
            if (result.Status == ToolResultStatuses.DependencyWait || result.ExitCode == 428) return new(PtcStatus.DependencyWait);
            if (!binding.Started || result.ExitCode == 403) return new(PtcStatus.Denied);
            _pendingResult = new SkillResult
            {
                Success = result.Success, Output = result.Output ?? "", Error = result.Error,
                ExitCode = result.ExitCode ?? 0, Status = result.Status
            };
            if (!result.Success) return new(PtcStatus.Failed);
            if (result.Output is not { Length: <= 65536 } output || !Allowed(path, directory))
                return new(PtcStatus.Denied);
            if (directory) return ProjectDirectory(path, output, args.GetProperty("max_entries").GetInt32());
            if (!scope.CanRelease(path, output)) return new(PtcStatus.Denied);
            return new(PtcStatus.Ok, JsonSerializer.SerializeToElement(new { text = output, completeness = "unknown" }));
        }));
    }

    private bool Allowed(string path, bool directory)
    {
        if (scope.Root != parent.WorkingDirectory || path.Length is < 1 or > 240 ||
            !Regex.IsMatch(path, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*\z") ||
            !scope.Includes(path, directory) || !guard.CanRead(parent.AgentInstanceId, scope.Root, path).Allowed)
            return false;
        string current = scope.Root;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        foreach (string part in path.Split('/'))
        {
            if (part.EndsWith('.') || Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return directory ? Directory.Exists(current) : File.Exists(current);
    }

    private PtcReply ProjectDirectory(string path, string json, int limit)
    {
        ListDirectoryResult? directory;
        try { directory = JsonSerializer.Deserialize<ListDirectoryResult>(json, Strict); }
        catch (JsonException) { return new(PtcStatus.InvalidResult); }
        if (directory is null || directory.Path.Replace('\\', '/') != path ||
            directory.Count != directory.Entries.Count || directory.Count > limit)
            return new(PtcStatus.InvalidResult);
        var entries = new List<object>();
        foreach (var item in directory.Entries)
        {
            if (item.Type is not ("file" or "directory") || item.Path != item.Name ||
                item.Path.Contains('/') || !Allowed(path + "/" + item.Path, item.Type == "directory")) continue;
            entries.Add(new { path = item.Path, type = item.Type });
        }
        return new(PtcStatus.Ok, JsonSerializer.SerializeToElement(new
        {
            entries, truncated = directory.Truncated || entries.Count != directory.Count
        }));
    }

    private sealed class ReadTicket(Func<CancellationToken, Task<PtcReply>> invoke) : IPtcTicket
    {
        public bool CanOverlap => false;
        public Task<PtcReply> ExecuteAsync(CancellationToken ct) => invoke(ct);
    }
}
