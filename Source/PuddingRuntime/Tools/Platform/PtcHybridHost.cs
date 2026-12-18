using System.Text.Json;
using Pudding.Ptc;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services;

/// <summary>Hybrid programs can only request ordinary, currently visible tool calls.
/// Identity, permissions, budget, workspace and the actual implementation stay with the host.</summary>
internal sealed class PtcHybridHost(
    PtcReadOnlyBridge bridge, ToolInvocationService facade, IPuddingToolRegistry registry,
    ToolInvocationRequest parent, MessageOrigin origin, IReadOnlySet<string> visible,
    PtcSampleLease journal, PtcReadDispatch dispatch, IKeyVaultService vault) : IPtcCallHost, IDisposable
{
    internal static readonly PtcCatalog Catalog = new([
        new("call", PtcType.Object(new("name", PtcType.Text), new("args", PtcType.JsonObject)),
            PtcType.Text, CanOverlap: true)
    ]);

    private readonly ExecutionUsageBudgetTracker _budget = new(parent.UsageBudget);
    private readonly Dictionary<Guid, PtcCall> _calls = [];
    private int _started;
    private bool _hasUsage;
    internal TokenUsageDto? Usage => !_hasUsage ? null : _budget.CreateUsageSnapshot() ?? new()
    {
        PromptTokens = (int)Math.Min(int.MaxValue, _budget.InputTokens),
        CompletionTokens = (int)Math.Min(int.MaxValue, _budget.OutputTokens),
        PromptCacheHitTokens = (int)Math.Min(int.MaxValue, _budget.CacheHitTokens)
    };

    internal async Task<PtcResult> RunAsync(string code, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct,
            parent.ExecutionResources?.Cancellation ?? default);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(dispatch.Limits.TimeoutMs);
        if (parent.ExecutionDeadlineUtc is { } outer && outer < deadline) deadline = outer;
        if (parent.ExecutionResources is { } resources && resources.Deadline < deadline) deadline = resources.Deadline;
        if (deadline <= DateTimeOffset.UtcNow) return new(PtcStatus.Timeout, [], false, 0, 0, 0, 0);
        var program = new PtcProgram(parent.ToolCallId, code, Catalog, dispatch.Budget, deadline, dispatch.Limits);
        using var worker = await bridge.PrepareWorkerAsync(stop.Token);
        var result = await worker.RunAsync(program, this, stop.Token);
        return result with { Started = _started, PeakConcurrency = Math.Min(_started, result.PeakConcurrency) };
    }

    private static string ChildId(PtcCall call) => new ToolCallId(call.Id.ToString("N")).Value;

    private void Record(PtcCall call, string phase, PtcStatus? status)
    {
        lock (journal)
            journal.Write(new PtcReadEvent(parent.ExecutionIdentity!.RunId, parent.ToolCallId, ChildId(call),
                call.Ordinal, call.Name, phase, status));
    }

    public ValueTask AcceptedAsync(PtcCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var payload = call.Arguments;
        string? requestedId = payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()
            : null;
        if (call.Name != "call" || payload.ValueKind != JsonValueKind.Object ||
            requestedId is null || !visible.Contains(requestedId) || !origin.AllowsToolInvocation(requestedId) ||
            requestedId.Equals("run_code", StringComparison.OrdinalIgnoreCase) ||
            !payload.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
        {
            var reason = requestedId is null
                ? "invalid call payload"
                : requestedId.Equals("run_code", StringComparison.OrdinalIgnoreCase)
                ? "recursive run_code not allowed"
                : !visible.Contains(requestedId)
                ? "tool not visible in current turn"
                : !origin.AllowsToolInvocation(requestedId)
                ? "tool not allowed for sender origin"
                : "invalid tool args";
            dispatch.RecordChildFailure(call.Ordinal, requestedId ?? call.Name, PtcStatus.Denied, reason);
            throw new PtcRejection(PtcStatus.Denied);
        }
        var child = call with { Name = requestedId, Arguments = args };
        _calls.Add(call.Id, child);
        Record(child, "accepted", null);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var child = _calls[call.Id];
        var context = new ToolExecutionContext
        {
            WorkspaceId = parent.WorkspaceId, SessionId = parent.SessionId, AgentInstanceId = parent.AgentInstanceId,
            ConfigurationAgentInstanceId = parent.ConfigurationAgentInstanceId, AgentTemplateId = parent.AgentTemplateId,
            WorkingDirectory = parent.WorkingDirectory, CapabilityPolicy = parent.CapabilityPolicy,
            ExecutionIdentity = parent.ExecutionIdentity, DiscoverableToolIds = parent.DiscoverableToolIds
        };
        if (registry.GetTool(child.Name, context) is not { } tool || tool.Descriptor.ToolId != child.Name ||
            tool.Descriptor.RuntimeStatus != "Available")
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.Denied, "tool unavailable");
            throw new PtcRejection(PtcStatus.Denied);
        }
        var canonical = HarnessToolCompatibilityAdapter.Normalize(child.Name, child.Arguments.GetRawText());
        if (canonical.ToolName != child.Name)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.Denied, "non-canonical tool name");
            throw new PtcRejection(PtcStatus.Denied);
        }
        dispatch.Admit(child);
        // The ticket pins its target. Permission mode is resolved at execution by the same
        // firewall as a direct call. Writes and calls with a finite usage account serialize.
        bool parallel = parent.UsageBudget is null &&
            tool.Descriptor.Safety == (ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe);
        return ValueTask.FromResult<IPtcTicket>(new Ticket(parallel, token =>
            InvokeAsync(child, tool, canonical.ArgumentsJson, token)));
    }

    private async Task<PtcReply> InvokeAsync(PtcCall child, IPuddingTool tool, string arguments, CancellationToken ct)
    {
        var id = ChildId(child);
        var request = parent with
        {
            ToolName = child.Name, ToolCallId = id, ArgumentsJson = ToolArgumentPolicy.ForDispatch(arguments),
            ExecutionIdentity = parent.ExecutionIdentity! with { ToolCallId = id },
            UsageBudget = _budget.CreateRemainingBudget()
        };
        var binding = new ToolExecutionBinding(tool, (context, token) =>
        {
            if (context.PermissionEvidence?.IsAllowed != true || context.ToolCallId != id ||
                context.ExecutionIdentity?.RunId != parent.ExecutionIdentity!.RunId)
                throw new PtcRejection(PtcStatus.Denied);
            Record(child, "started", null);
            Interlocked.Increment(ref _started);
            return ValueTask.CompletedTask;
        });
        var result = await facade.InvokeCoreAsync(request, binding, ct);
        if (result.DelegatedUsage is { } usage)
        {
            lock (_budget)
            {
                _hasUsage = true;
                if (_budget.RecordDelegatedUsage(usage).ShouldStop)
                {
                    dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.BudgetExceeded, "delegated usage budget exceeded");
                    return new(PtcStatus.BudgetExceeded);
                }
            }
        }
        if (result.Status == ToolResultStatuses.HumanDecisionRequired)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.HumanDecisionRequired, result.Error);
            return new(PtcStatus.HumanDecisionRequired);
        }
        if (result.Status == ToolResultStatuses.DependencyWait || result.ExitCode == 428)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.DependencyWait, result.Error);
            return new(PtcStatus.DependencyWait);
        }
        if (!binding.Started || result.ExitCode == 403)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.Denied, result.Error);
            return new(PtcStatus.Denied);
        }
        if (!result.Success)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.Failed, result.Error);
            return new(PtcStatus.Failed);
        }
        if (result.ToolContentParts is { Count: > 0 })
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.InvalidResult, "unsupported tool content parts");
            return new(PtcStatus.InvalidResult);
        }
        if (result.OutputLength > dispatch.Limits.ValueBytes)
        {
            dispatch.RecordChildFailure(child.Ordinal, child.Name, PtcStatus.OutputLimit, $"output length {result.OutputLength} exceeds limit {dispatch.Limits.ValueBytes}");
            return new(PtcStatus.OutputLimit);
        }
        var text = await vault.StripAsync(result.Output ?? "", ct);
        return new(PtcStatus.Ok, JsonSerializer.SerializeToElement(text));
    }

    public ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct)
    {
        if (_calls.Remove(call.Id, out var child))
        {
            Record(child, "terminal", reply.Status);
            if (reply.Status != PtcStatus.Ok)
                dispatch.RecordChildFailure(child.Ordinal, child.Name, reply.Status);
            dispatch.Failures.Observe(PtcReadDispatch.Key(child), new SkillResult
            {
                Success = reply.Status == PtcStatus.Ok, Output = "",
                Error = reply.Status == PtcStatus.Ok ? null : reply.Status.ToString()
            });
        }
        else
        {
            Record(call with { Name = "unknown" }, "terminal", reply.Status);
            if (reply.Status != PtcStatus.Ok)
                dispatch.RecordChildFailure(call.Ordinal, "unknown", reply.Status);
        }
        return ValueTask.CompletedTask;
    }

    public void Dispose() => _budget.Dispose();

    private sealed class Ticket(bool overlap, Func<CancellationToken, Task<PtcReply>> execute) : IPtcTicket
    {
        public bool CanOverlap => overlap;
        public Task<PtcReply> ExecuteAsync(CancellationToken ct) => execute(ct);
    }
}
