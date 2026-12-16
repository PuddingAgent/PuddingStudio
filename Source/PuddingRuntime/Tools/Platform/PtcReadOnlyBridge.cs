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
using PuddingRuntime.Services.Plugins;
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
    internal PtcLimits Limits { get; init; } = new(Parallelism: 1);
    internal PtcTargets? Targets { get; init; }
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

internal sealed record PtcTargets(IPuddingTool List, IPuddingTool Read);

public sealed class PtcReadOnlyBridge(IToolInvocationService invocations, IPuddingToolRegistry registry,
    IAgentWorkspaceGuard? guard = null, PuddingCode.Configuration.PuddingDataPaths? paths = null)
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    internal PuddingCode.Configuration.PuddingDataPaths? Paths => paths;
    internal bool Uses(IToolInvocationService? service) => ReferenceEquals(service, invocations);
    internal Task<ToolInvocationResult> InvokeProgramAsync(ToolInvocationRequest request,
        ToolExecutionBinding binding, CancellationToken ct) =>
        ((ToolInvocationService)invocations).InvokeCoreAsync(request, binding, ct);
    private static string PackagePath(PuddingCode.Configuration.PuddingDataPaths? data) => data is null
        ? Path.Combine(AppContext.BaseDirectory, "ptc", "win-x64")
        : Path.Combine(data.RuntimeRoot, "ptc", "worker-" + typeof(PtcRunner).Module.ModuleVersionId.ToString("N"));
    private readonly PtcRunner _runner = new(PackagePath(paths));

    internal static readonly PtcCatalog Catalog = new([
        new("list_dir", PtcType.Object(new("path", PtcType.Text), new("pattern", PtcType.Text, true),
                new("max_entries", PtcType.Integer)),
            PtcType.Object(new("entries", PtcType.List(PtcType.Object(new("path", PtcType.Text),
                new("type", PtcType.Text)))), new("truncated", PtcType.Boolean))),
        new("file_read", PtcType.Object(new("path", PtcType.Text), new("head_lines", PtcType.Integer, true),
                new("offset_lines", PtcType.Integer, true), new("limit_lines", PtcType.Integer, true)),
            PtcType.Object(new("text", PtcType.Text), new("completeness", PtcType.Text)), CanOverlap: true)
    ]);

    internal PtcTargets? Resolve(ToolExecutionContext context)
    {
        if (guard is null || invocations is not ToolInvocationService facade ||
            !facade.SupportsBoundCalls(registry, guard) ||
            !guard.CanExecuteTool(context.AgentInstanceId, "run_code").Allowed ||
            registry.GetTool("run_code", context) is not null) return null;
        var allowed = registry.ListAvailable(context.CapabilityPolicy, context).Select(d => d.ToolId)
            .ToHashSet(StringComparer.Ordinal);
        // Pin the permission-checked wrapper itself, never dispatch to an unwrapped implementation.
        if (!Catalog.Names.All(allowed.Contains) ||
            registry.GetTool("file_read", context) is not { } read ||
            registry.GetTool("list_dir", context) is not { } list ||
            !HostToolContributions.IsImplementation<FileReadTool>(read) ||
            !HostToolContributions.IsImplementation<ListDirectoryTool>(list)) return null;
        return new(list, read);
    }

    internal async Task<bool> ProbeAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var package = PackagePath(paths);
        await ProvisionGate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(package) && paths is not null)
                PtcPackage.Provision(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "nodejs", "node.exe"), package);
        }
        finally { ProvisionGate.Release(); }
        var probe = new PtcProgram("probe", "inspect(1)", Catalog, new PtcBudget(1),
            DateTimeOffset.UtcNow.AddSeconds(8), new(Parallelism: 1));
        var result = await _runner.RunAsync(probe, new PtcProbeHost(), ct);
        return result.Status == PtcStatus.Ok && result.Output.Count == 1 && result.Output[0].GetRawText() == "1";
    }

    private sealed class PtcProbeHost : IPtcCallHost
    {
        public ValueTask AcceptedAsync(PtcCall call, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct) => throw new InvalidOperationException();
    }

    internal async Task<PtcResult> RunAsync(ToolInvocationRequest parent, MessageOrigin origin, IPtcReadScope scope,
        string code, PtcReadDispatch dispatch, CancellationToken ct)
    {
        if (guard is null || invocations is not ToolInvocationService facade ||
            !facade.SupportsBoundCalls(registry, guard) || parent.ToolName != "run_code" ||
            parent.ExecutionIdentity is not { Kind: RuntimeExecutionKind.ConversationTurn } identity ||
            string.IsNullOrWhiteSpace(identity.RunId) || string.IsNullOrWhiteSpace(parent.AgentInstanceId) ||
            !origin.AllowsToolInvocation(parent.ToolName) || parent.CapabilityPolicy is null ||
            parent.WorkingDirectory != scope.Root || !Path.IsPathFullyQualified(scope.Root) ||
            parent.DiscoverableToolIds is not { } visible || !Catalog.Names.All(visible.Contains))
            return Denied();

        var context = new ToolExecutionContext
        {
            SessionId = parent.SessionId, WorkspaceId = parent.WorkspaceId, WorkingDirectory = scope.Root,
            AgentInstanceId = parent.AgentInstanceId, AgentTemplateId = parent.AgentTemplateId,
            ConfigurationAgentInstanceId = parent.ConfigurationAgentInstanceId,
            CapabilityPolicy = parent.CapabilityPolicy, ExecutionIdentity = identity, Trace = parent.Trace
        };
        var current = Resolve(context);
        if (current is null || dispatch.Targets is { } pinned &&
            (!ReferenceEquals(pinned.Read, current.Read) || !ReferenceEquals(pinned.List, current.List)))
            return Denied();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, parent.ExecutionResources?.Cancellation ?? default);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        if (parent.ExecutionDeadlineUtc is { } outer && outer < deadline) deadline = outer;
        if (parent.ExecutionResources is { } resources && resources.Deadline < deadline) deadline = resources.Deadline;
        var request = parent with
        {
            ExecutionDeadlineUtc = deadline, DiscoverableToolIds = Catalog.Names.ToFrozenSet(StringComparer.Ordinal)
        };
        var host = new PtcReadHost(facade, guard, request, origin, scope, dispatch, current.List, current.Read);
        var program = new PtcProgram(parent.ToolCallId, code, Catalog, dispatch.Budget, deadline, dispatch.Limits);
        var result = await _runner.RunAsync(program, host, stop.Token);
        return result with { Started = host.Started, PeakConcurrency = Math.Min(host.Started, result.PeakConcurrency) };

        static PtcResult Denied() => new(PtcStatus.Denied, [], false, 0, 0, 0, 0);
    }
}

internal sealed class PtcReadHost(ToolInvocationService facade, IAgentWorkspaceGuard guard,
    ToolInvocationRequest parent, MessageOrigin origin, IPtcReadScope scope,
    PtcReadDispatch dispatch, IPuddingTool list, IPuddingTool read) : IPtcCallHost
{
    public int Started { get; private set; }
    private readonly Dictionary<Guid, (PtcReadBarrier Barrier, Task<ToolInvocationResult> Invocation)> _pending = [];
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
    public async ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct)
    {
        var status = reply.Status;
        if (_pending.Remove(call.Id, out var ticket))
        {
            ticket.Barrier.Commit();
            try
            {
                var result = await ticket.Invocation.WaitAsync(ct);
                if (status is PtcStatus.Ok or PtcStatus.Failed)
                {
                    if (result.ToolCallId != ChildId(call) || result.ToolName != call.Name ||
                        result.Success != (status == PtcStatus.Ok) ||
                        !Allowed(call.Arguments.GetProperty("path").GetString()!, call.Name == "list_dir"))
                        status = PtcStatus.Denied;
                    else
                        dispatch.Failures.Observe(PtcReadDispatch.Key(call), new SkillResult
                        {
                            Success = result.Success, Output = result.Output ?? "", Error = result.Error,
                            ExitCode = result.ExitCode ?? 0, Status = result.Status
                        });
                }
            }
            catch (OperationCanceledException) when (ticket.Invocation.IsCanceled && !ct.IsCancellationRequested)
            {
                if (status is PtcStatus.Ok or PtcStatus.Failed) status = PtcStatus.Denied;
            }
        }
        await RecordAsync(call, "terminal", status, ct);
        if (status != reply.Status) throw new PtcRejection(status);
    }

    public async ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct)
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
        var barrier = new PtcReadBarrier();
        IPuddingTool target = directory ? list : read;
        var binding = new ToolExecutionBinding(target, async (context, token) =>
        {
            if (!Allowed(path, directory) || context.ToolCallId != request.ToolCallId ||
                context.ExecutionIdentity?.RunId != parent.ExecutionIdentity!.RunId ||
                context.PermissionEvidence?.IsAllowed != true) throw new PtcRejection(PtcStatus.Denied);
            await RecordAsync(call, "started", null, token);
            Started++;
        }) { ReadBarrier = barrier };

        // Admission and audit happen only on the serialized host callbacks. A denied
        // invocation returns before reaching the gate and never occupies a body slot.
        var invocation = facade.InvokeCoreAsync(request, binding, ct);
        if (await Task.WhenAny(barrier.Admitted, invocation) == invocation)
        {
            var refusal = await invocation;
            throw new PtcRejection(refusal.Status switch
            {
                ToolResultStatuses.HumanDecisionRequired => PtcStatus.HumanDecisionRequired,
                ToolResultStatuses.DependencyWait => PtcStatus.DependencyWait,
                _ when refusal.ExitCode == 428 => PtcStatus.DependencyWait,
                _ => PtcStatus.Denied
            });
        }
        _pending.Add(call.Id, (barrier, invocation));
        bool overlap = !directory && target.Descriptor.Safety.HasFlag(
            ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe);
        return new ReadTicket(overlap, async token =>
        {
            var body = barrier.Run();
            if (await Task.WhenAny(body, invocation) == invocation)
            {
                await invocation;
                return new(PtcStatus.HostError);
            }
            var result = await body;
            token.ThrowIfCancellationRequested();
            if (result.DelegatedUsage is not null || result.ToolContentParts is { Count: > 0 })
                return new(PtcStatus.InvalidResult);
            if (result.Status == ToolResultStatuses.HumanDecisionRequired) return new(PtcStatus.HumanDecisionRequired);
            if (result.Status == ToolResultStatuses.DependencyWait || result.ExitCode == 428) return new(PtcStatus.DependencyWait);
            if (result.ExitCode == 403) return new(PtcStatus.Denied);
            if (!result.Success) return new(PtcStatus.Failed);
            if (result.Output is not { Length: <= 65536 } output) return new(PtcStatus.Denied);
            if (directory) return ProjectDirectory(path, output, args.GetProperty("max_entries").GetInt32());
            if (!scope.CanRelease(path, output)) return new(PtcStatus.Denied);
            return new(PtcStatus.Ok, JsonSerializer.SerializeToElement(new { text = output, completeness = "unknown" }));
        });
    }

    private bool Allowed(string path, bool directory)
    {
        if (scope.Root != parent.WorkingDirectory || path.Length is < 1 or > 240 ||
            !Regex.IsMatch(path, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*\z") ||
            !scope.Includes(path, directory))
            return false;
        // The guard normalizes paths relative to the process, while these tool arguments
        // are relative to the pinned workspace. Never let the process CWD select the file.
        if (!guard.CanRead(parent.AgentInstanceId, scope.Root, Path.Combine(scope.Root, path)).Allowed)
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

    private sealed class ReadTicket(bool overlap, Func<CancellationToken, Task<PtcReply>> invoke) : IPtcTicket
    {
        public bool CanOverlap => overlap;
        public Task<PtcReply> ExecuteAsync(CancellationToken ct) => invoke(ct);
    }
}
