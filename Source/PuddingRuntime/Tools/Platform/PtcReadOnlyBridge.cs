using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pudding.Ptc;
using PuddingCode.Abstractions;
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
// Only an approved sample or a frozen source view. No default workspace fallback.
internal interface IPtcReadScope
{
    string Root { get; }
    bool Includes(string relativePath, bool directory);
    bool CanRelease(string relativePath, string text);
    ValueTask RecordAsync(PtcReadEvent item, CancellationToken ct);
}

internal sealed record PtcReadEvent(string RunId, string RootCallId, string ChildCallId, int Ordinal,
    string Tool, string Phase, PtcStatus? Status);

internal sealed record PtcChildFailure(int Ordinal, string ToolName, PtcStatus Status, string? Error = null);

// One account per dispatch. Its owner serializes programs, as in the existing tool loop.
internal sealed record PtcReadDispatch(PtcBudget Budget, FailedToolCallTracker Failures,
    IDictionary<string, int> Repeats, int MaxSameToolRepeat)
{
    private const int MaxRecordedChildFailures = 8;
    private readonly object _childFailuresLock = new();
    private readonly List<PtcChildFailure> _childFailures = [];

    internal PtcLimits Limits { get; init; } = new(Parallelism: 1);
    internal PtcTargets? Targets { get; init; }
    internal PtcRunner.PreparedWorker? Worker { get; init; }
    // Both pilot schemas are flat. Reordering JSON keys cannot bypass the repeat limit.
    internal static string Key(PtcCall call) => call.Name + "|" + JsonSerializer.Serialize(
        call.Arguments.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => p.Value));

    internal void RecordChildFailure(int ordinal, string toolName, PtcStatus status, string? error = null)
    {
        if (status == PtcStatus.Ok) return;
        lock (_childFailuresLock)
        {
            if (_childFailures.Any(f => f.Ordinal == ordinal) || _childFailures.Count >= MaxRecordedChildFailures)
                return;
            _childFailures.Add(new PtcChildFailure(
                ordinal,
                string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName,
                status,
                string.IsNullOrWhiteSpace(error) ? null : error));
        }
    }

    internal IReadOnlyList<PtcChildFailure> GetChildFailures()
    {
        lock (_childFailuresLock)
            return _childFailures.ToArray();
    }

    internal void Admit(PtcCall call)
    {
        var key = Key(call);
        Repeats.TryGetValue(key, out int count);
        if (count >= MaxSameToolRepeat)
        {
            RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Denied, $"repeat limit ({MaxSameToolRepeat}) reached");
            throw new PtcRejection(PtcStatus.Denied);
        }
        if (Failures.TryCreateBlockedResult(key, out _))
        {
            RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Denied, "blocked by prior repeated failure");
            throw new PtcRejection(PtcStatus.Denied);
        }
        Repeats[key] = count + 1;
    }
}

internal sealed record PtcTargets(PtcCatalog Catalog, IPuddingTool List, IPuddingTool Read,
    IPuddingTool? Grep, IPuddingTool? Find)
{
    public bool SameTools(PtcTargets other) =>
        ReferenceEquals(List, other.List) && ReferenceEquals(Read, other.Read) &&
        ReferenceEquals(Grep, other.Grep) && ReferenceEquals(Find, other.Find);
}

public sealed class PtcReadOnlyBridge(IToolInvocationService invocations, IPuddingToolRegistry registry,
    IAgentWorkspaceGuard? guard = null, PuddingCode.Configuration.PuddingDataPaths? paths = null,
    IWorkspaceProjectRootResolver? projectRoots = null)
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    internal PuddingCode.Configuration.PuddingDataPaths? Paths => paths;
    internal string? ResolveProjectRoot(string workspaceId) => projectRoots?.ResolveProjectRoot(workspaceId);
    internal bool Uses(IToolInvocationService? service) => ReferenceEquals(service, invocations);
    internal bool SupportsHybrid(string agentId) =>
        guard is not null && invocations is ToolInvocationService facade &&
        facade.SupportsBoundCalls(registry, guard) && guard.CanExecuteTool(agentId, "run_code").Allowed;

    internal PtcHybridHost CreateHybridHost(ToolInvocationRequest parent, MessageOrigin origin,
        IReadOnlySet<string> visible, PtcSampleLease journal, PtcReadDispatch dispatch, IKeyVaultService vault) =>
        new(this, (ToolInvocationService)invocations, registry, parent, origin, visible, journal, dispatch, vault);
    internal Task<ToolInvocationResult> InvokeNativeAsync(ToolInvocationRequest request, CancellationToken ct) =>
        invocations.InvokeAsync(request, ct);
    internal bool CanReadSource(string agentId, string root, string path) =>
        guard?.CanRead(agentId, root, Path.Combine(root, path)).Allowed == true;
    internal Task<ToolInvocationResult> InvokeProgramAsync(ToolInvocationRequest request,
        ToolExecutionBinding binding, CancellationToken ct) =>
        ((ToolInvocationService)invocations).InvokeCoreAsync(request, binding, ct);
    internal static string PackagePath(PuddingCode.Configuration.PuddingDataPaths? data) => data is null
        ? Path.Combine(AppContext.BaseDirectory, "ptc", "win-x64")
        : Path.Combine(data.RuntimeRoot, "ptc", "worker-" + typeof(PtcRunner).Module.ModuleVersionId.ToString("N"));
    private readonly PtcRunner _runner = new(PackagePath(paths));

    /// <summary>Only retire private packages with the exact layout produced by PtcPackage.Provision.</summary>
    public static int CollectStalePackages(PuddingCode.Configuration.PuddingDataPaths data, CancellationToken ct)
    {
        var current = new DirectoryInfo(PackagePath(data));
        var root = current.Parent!;
        for (var parent = root; parent != null; parent = parent.Parent)
            if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 0;

        int removed = 0;
        foreach (var worker in root.EnumerateDirectories("worker-*"))
        {
            ct.ThrowIfCancellationRequested();
            if (worker.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(worker.Name["worker-".Length..], "N", out _) ||
                worker.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                var entries = worker.EnumerateFileSystemInfos().Take(3).ToArray();
                if (entries.Length != 2 || entries.Any(f => f is not FileInfo ||
                    f.Attributes.HasFlag(FileAttributes.ReparsePoint) || f.Name is not ("node.exe" or "worker.cjs"))) continue;
                var node = Path.Combine(worker.FullName, "node.exe");
                var script = Path.Combine(worker.FullName, "worker.cjs");
                // IsolatedProcess pins both files with FileShare.Read throughout preparation and execution.
                using (File.OpenHandle(node, FileMode.Open, FileAccess.Read, FileShare.Delete))
                using (File.OpenHandle(script, FileMode.Open, FileAccess.Read, FileShare.Delete))
                {
                    File.Delete(node);
                    File.Delete(script);
                }
                worker.Delete();
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A live worker or an incomplete deployment can be retried on the next sweep.
            }
        }
        return removed;
    }

    internal PtcTargets? Resolve(ToolExecutionContext context, PtcCatalog catalog)
    {
        if (guard is null || invocations is not ToolInvocationService facade ||
            !facade.SupportsBoundCalls(registry, guard) ||
            !guard.CanExecuteTool(context.AgentInstanceId, "run_code").Allowed ||
            registry.GetTool("run_code", context) is not null) return null;
        var allowed = registry.ListAvailable(context.CapabilityPolicy, context).Select(d => d.ToolId)
            .ToHashSet(StringComparer.Ordinal);
        // Pin the permission-checked wrapper itself, never dispatch to an unwrapped implementation.
        if (!catalog.Names.All(allowed.Contains) ||
            registry.GetTool("file_read", context) is not { } read ||
            registry.GetTool("list_dir", context) is not { } list ||
            !HostToolContributions.IsImplementation<FileReadTool>(read) ||
            !HostToolContributions.IsImplementation<ListDirectoryTool>(list)) return null;
        IPuddingTool? grep = null, find = null;
        if (catalog.Names.Contains("search_grep") &&
            ((grep = registry.GetTool("search_grep", context)) is null ||
             !HostToolContributions.IsImplementation<SearchGrepTool>(grep))) return null;
        if (catalog.Names.Contains("file_search") &&
            ((find = registry.GetTool("file_search", context)) is null ||
             !HostToolContributions.IsImplementation<FileSearchTool>(find))) return null;
        return new(catalog, list, read, grep, find);
    }

    internal async Task<PtcRunner.PreparedWorker> PrepareWorkerAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var package = PackagePath(paths);
        await ProvisionGate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(package) && paths is not null)
                PtcPackage.Provision(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "nodejs", "node.exe"), package);
        }
        finally { ProvisionGate.Release(); }
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(8));
        return await _runner.PrepareAsync(startup.Token);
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
            parent.DiscoverableToolIds is not { } visible)
            return Denied();
        var catalog = dispatch.Targets?.Catalog ?? PtcReadCatalog.Basic;
        if (!catalog.Names.All(visible.Contains)) return Denied();

        var context = new ToolExecutionContext
        {
            SessionId = parent.SessionId, WorkspaceId = parent.WorkspaceId, WorkingDirectory = scope.Root,
            AgentInstanceId = parent.AgentInstanceId, AgentTemplateId = parent.AgentTemplateId,
            ConfigurationAgentInstanceId = parent.ConfigurationAgentInstanceId,
            CapabilityPolicy = parent.CapabilityPolicy, ExecutionIdentity = identity, Trace = parent.Trace
        };
        var current = Resolve(context, catalog);
        if (current is null || dispatch.Targets is { } pinned && !pinned.SameTools(current))
            return Denied();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, parent.ExecutionResources?.Cancellation ?? default);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        if (parent.ExecutionDeadlineUtc is { } outer && outer < deadline) deadline = outer;
        if (parent.ExecutionResources is { } resources && resources.Deadline < deadline) deadline = resources.Deadline;
        var request = parent with
        {
            ExecutionDeadlineUtc = deadline, DiscoverableToolIds = catalog.Names.ToFrozenSet(StringComparer.Ordinal)
        };
        var host = new PtcReadHost(facade, guard, request, origin, scope, dispatch, current);
        var program = new PtcProgram(parent.ToolCallId, code, catalog, dispatch.Budget, deadline, dispatch.Limits);
        var result = dispatch.Worker is { } ready
            ? await ready.RunAsync(program, host, stop.Token)
            : await _runner.RunAsync(program, host, stop.Token);
        return result with { Started = host.Started, PeakConcurrency = Math.Min(host.Started, result.PeakConcurrency) };

        static PtcResult Denied() => new(PtcStatus.Denied, [], false, 0, 0, 0, 0);
    }
}

internal sealed class PtcReadHost(ToolInvocationService facade, IAgentWorkspaceGuard guard,
    ToolInvocationRequest parent, MessageOrigin origin, IPtcReadScope scope,
    PtcReadDispatch dispatch, PtcTargets targets) : IPtcCallHost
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
            targets.Catalog.Names.Contains(call.Name) ? call.Name : "unknown", phase, status), ct);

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
                        !Authorized(call))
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
        if (status != PtcStatus.Ok)
            dispatch.RecordChildFailure(call.Ordinal, call.Name, status);
        if (status != reply.Status) throw new PtcRejection(status);
    }

    public async ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var args = call.Arguments;
        bool search = call.Name is "file_search" or "search_grep";
        bool directory = search || call.Name == "list_dir";
        var path = args.GetProperty(search ? "directory" : "path").GetString()!;
        if (!origin.AllowsToolInvocation(call.Name) || !Authorized(call))
        {
            dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Denied, "tool or path not authorized");
            throw new PtcRejection(PtcStatus.Denied);
        }
        IScopedSearchFiles? files = scope is PtcSampleLease { Source: { } source }
            ? new ScopedCodeFiles(source, path, directory)
            : search ? scope as IScopedSearchFiles : null;
        long? Number(string key) => args.TryGetProperty(key, out var n) ? n.GetInt64() : null;
        if (directory)
        {
            if (Number(search ? "max_results" : "max_entries") is not (>= 1 and <= 64) ||
                args.TryGetProperty("pattern", out var pattern) &&
                !Regex.IsMatch(pattern.GetString()!, @"\A[A-Za-z0-9*?_.-]{1,64}\z"))
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.InvalidArguments, "invalid directory arguments");
                throw new PtcRejection(PtcStatus.InvalidArguments);
            }
            if (call.Name == "search_grep")
            {
                var query = args.GetProperty("query").GetString()!;
                if (string.IsNullOrWhiteSpace(query) || query.Length > 128 || query.Any(char.IsControl))
                {
                    dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.InvalidArguments, "invalid grep query");
                    throw new PtcRejection(PtcStatus.InvalidArguments);
                }
            }
        }
        else
        {
            var head = Number("head_lines");
            var offset = Number("offset_lines");
            var limit = Number("limit_lines");
            if (head.HasValue ? head is < 1 or > 400 || offset.HasValue || limit.HasValue
                : offset is not (>= 0 and <= int.MaxValue - 400) || limit is not (>= 1 and <= 400))
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.InvalidArguments, "invalid line range arguments");
                throw new PtcRejection(PtcStatus.InvalidArguments);
            }
        }

        dispatch.Admit(call);
        var request = parent with
        {
            ToolName = call.Name, ToolCallId = ChildId(call),
            ArgumentsJson = ToolArgumentPolicy.ForDispatch(args.GetRawText()),
            ExecutionIdentity = parent.ExecutionIdentity! with { ToolCallId = ChildId(call) }
        };
        var barrier = new PtcReadBarrier();
        IPuddingTool target = call.Name switch
        {
            "list_dir" => targets.List,
            "file_read" => targets.Read,
            "search_grep" when targets.Grep is { } grep => grep,
            "file_search" when targets.Find is { } find => find,
            _ => throw new PtcRejection(PtcStatus.Denied)
        };
        var binding = new ToolExecutionBinding(target, async (context, token) =>
        {
            if (!Authorized(call) || context.ToolCallId != request.ToolCallId ||
                context.ExecutionIdentity?.RunId != parent.ExecutionIdentity!.RunId ||
                context.PermissionEvidence?.IsAllowed != true) throw new PtcRejection(PtcStatus.Denied);
            await RecordAsync(call, "started", null, token);
            Started++;
        }) { ReadBarrier = barrier, SearchFiles = files };

        // Admission and audit happen only on the serialized host callbacks. A denied
        // invocation returns before reaching the gate and never occupies a body slot.
        var invocation = facade.InvokeCoreAsync(request, binding, ct);
        if (await Task.WhenAny(barrier.Admitted, invocation) == invocation)
        {
            var refusal = await invocation;
            var refusalStatus = refusal.Status switch
            {
                ToolResultStatuses.HumanDecisionRequired => PtcStatus.HumanDecisionRequired,
                ToolResultStatuses.DependencyWait => PtcStatus.DependencyWait,
                _ when refusal.ExitCode == 428 => PtcStatus.DependencyWait,
                _ => PtcStatus.Denied
            };
            dispatch.RecordChildFailure(call.Ordinal, call.Name, refusalStatus, refusal.Error);
            throw new PtcRejection(refusalStatus);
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
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.InvalidResult, "unsupported tool output");
                return new(PtcStatus.InvalidResult);
            }
            if (result.Status == ToolResultStatuses.HumanDecisionRequired)
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.HumanDecisionRequired, result.Error);
                return new(PtcStatus.HumanDecisionRequired);
            }
            if (result.Status == ToolResultStatuses.DependencyWait || result.ExitCode == 428)
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.DependencyWait, result.Error);
                return new(PtcStatus.DependencyWait);
            }
            if (result.ExitCode == 403)
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Denied, result.Error);
                return new(PtcStatus.Denied);
            }
            if (!result.Success)
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Failed, result.Error);
                return new(PtcStatus.Failed);
            }
            if (result.Output is not { Length: <= 65536 } output)
            {
                dispatch.RecordChildFailure(call.Ordinal, call.Name, PtcStatus.Denied, "output exceeds size limit");
                return new(PtcStatus.Denied);
            }
            if (search) return ProjectSearch(call.Name, output, args.GetProperty("max_results").GetInt32());
            if (directory) return ProjectDirectory(path, output, args.GetProperty("max_entries").GetInt32());
            if (files is ScopedCodeFiles)
            {
                using var doc = JsonDocument.Parse(output, new() { AllowDuplicateProperties = false, MaxDepth = 2 });
                var window = doc.RootElement;
                if (!scope.CanRelease(path, window.GetProperty("text").GetString()!)) return new(PtcStatus.Denied);
                return new(PtcStatus.Ok, window.Clone());
            }
            if (!scope.CanRelease(path, output)) return new(PtcStatus.Denied);
            return new(PtcStatus.Ok, JsonSerializer.SerializeToElement(new { text = output, completeness = "unknown" }));
        });
    }

    private bool Authorized(PtcCall call)
    {
        if (call.Name is "list_dir" or "file_read")
            return Allowed(call.Arguments.GetProperty("path").GetString()!, call.Name == "list_dir");
        if (call.Name is not ("search_grep" or "file_search")) return false;
        var dir = call.Arguments.GetProperty("directory").GetString()!;
        if (!Allowed(dir, true)) return false;
        if (scope is PtcSampleLease { Source: { } source })
            return ScopedCodeFiles.Below(source, dir).All(p => CanRead(p));
        return scope is IScopedSearchFiles files && files.RelativePaths.All(p => Allowed(p, false));
    }

    private bool CanRead(string path) =>
        guard.CanRead(parent.AgentInstanceId, scope.Root, Path.Combine(scope.Root, path)).Allowed;

    private bool Allowed(string path, bool directory)
    {
        // Exact, case-sensitive membership in the immutable view precedes all model-directed path handling.
        if (scope is PtcSampleLease { Source: { } source })
            return scope.Root == parent.WorkingDirectory && source.Contains(path, directory) && CanRead(path);
        if (scope.Root != parent.WorkingDirectory || path.Length is < 1 or > 240 ||
            !Regex.IsMatch(path, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*\z") ||
            !scope.Includes(path, directory))
            return false;
        // The guard normalizes paths relative to the process, while these tool arguments
        // are relative to the pinned workspace. Never let the process CWD select the file.
        if (!CanRead(path))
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

    private PtcReply ProjectSearch(string name, string json, int limit)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false, MaxDepth = 6 });
            var result = doc.RootElement;
            bool grep = name == "search_grep";
            var items = result.GetProperty(grep ? "matches" : "paths");
            if (items.GetArrayLength() > limit) return new(PtcStatus.InvalidResult);
            foreach (var item in items.EnumerateArray())
            {
                var path = (grep ? item.GetProperty("path") : item).GetString()!;
                if (!Allowed(path, false) || grep && !scope.CanRelease(path, item.GetProperty("text").GetString()!))
                    return new(PtcStatus.Denied);
            }
            return new(PtcStatus.Ok, result.Clone());
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return new(PtcStatus.InvalidResult);
        }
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
                item.Path.Contains('/') || !Allowed(path == "." ? item.Path : path + "/" + item.Path, item.Type == "directory")) continue;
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
