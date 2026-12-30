using System.Collections.Concurrent;
using System.IO.Enumeration;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

public interface IStageModelHealth
{
    Task<bool> AvailableAsync(UnifiedModel model, CancellationToken ct);
}

/// <summary>Admission and reservation share the same SQLite write transaction, including manual dispatch.</summary>
public sealed class StageModelRouter(IModelPoolResolver resolver, IStageModelHealth health)
{
    private readonly ConcurrentDictionary<(string, string, string), DateTimeOffset> cooling = new();
    private readonly ConcurrentDictionary<(string, string), long> rotations = new();

    internal void Cool(TaskStage stage, string reason)
    {
        if (stage.SourceKind == null || stage.ProviderId == null || stage.ModelId == null) return;
        var providerWide = reason is "insufficient_balance" or "circuit_open" or "cli_start_failed";
        cooling[(stage.SourceKind, stage.ProviderId, providerWide ? "" : stage.ModelId)] = DateTimeOffset.UtcNow.AddSeconds(30);
    }

    private bool Cooling(string source, string provider, string model, DateTimeOffset now)
    {
        var key = (source, provider, model);
        if (!cooling.TryGetValue(key, out var expires)) return false;
        if (expires > now) return true;
        cooling.TryRemove(new KeyValuePair<(string, string, string), DateTimeOffset>(key, expires));
        return false;
    }

    internal async Task<TaskStage> SelectAsync(PlatformDbContext db, WorkspaceTaskEntity task, TaskStage stage,
        FleetAgentStatus[] fleet, string? requested, string? author, bool retry, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var running = await StageStorage.Rows<TaskStage>(db,
            $"SELECT body Value FROM task_stages WHERE state='running' AND id!={stage.StageId}", ct);
        var local = await db.Database.SqlQuery<string>(
            $"SELECT id Value FROM task_stages WHERE ws={ws} AND state='running'").ToListAsync(ct);
        var busy = (await db.AgentExecutionReservations.Where(x => x.WorkspaceId == ws && x.Status == "active")
            .Select(x => x.AgentId).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var external = fleet.Where(a => a.Status == "busy" && a.Lifecycle == "TaskBound" &&
            a.AgentId != stage.AgentId && !running.Any(s => s.AgentId == a.AgentId)).ToArray();
        var slots = await StageStorage.Slots(db, ws, task.TaskId, ct);
        var preferences = stage.PreferredAgentIds.Concat(slots.Where(s => s.Role == stage.StageKey)
            .Select(s => s.AgentId)).Append(task.PreferredAgentId).ToList();
        var now = DateTimeOffset.UtcNow;
        var attempted = retry ? stage.AttemptedMembers ?? [] : Array.Empty<string>();
        var full = false;
        foreach (var id in ByPurpose(stage, task.Title, retry))
        {
            if (retry && stage.PoolId != id) continue;
            if (await resolver.ResolveAsync(ws, id, ct) is not { Pool: { IsEnabled: true } pool } resolved ||
                stage.StageKey == "implement" && !pool.AllowCodeWrite) continue;
            var global = pool.Scope == "global";
            if (retry && global != stage.GlobalPool) continue;
            var occupied = running.Where(s => s.PoolId == id && s.GlobalPool == global &&
                (global || local.Contains(s.StageId))).ToArray();
            if (occupied.Length >= pool.MaxConcurrent) { full = true; continue; }
            var mode = stage.AgentAcquisitionMode == "inherit_pool" ? pool.AgentAcquisitionMode : stage.AgentAcquisitionMode;
            var candidates = resolved.Candidates.Where(c => !attempted.Contains(c.Member.MemberId) &&
                c.Model.IsAvailable && c.Member.Enabled &&
                !stage.ExcludedModelPatterns.Any(p => FileSystemName.MatchesSimpleExpression(p, c.Model.ModelId, true)) &&
                (task.ExecutionWindow != TaskExecutionWindow.OffPeakOnly || OffPeak(c))).ToArray();
            foreach (var c in Ordered(pool, candidates, global ? "" : ws, Used, OffPeak))
            {
                var model = c.Model;
                var member = c.Member;
                var source = model.SourceKind;
                var provider = model.ProviderId;
                var name = model.ModelId;
                if (Cooling(source, provider, "", now) || Cooling(source, provider, name, now) ||
                    !await health.AvailableAsync(model, ct)) continue;
                bool Matches(FleetAgentStatus a) => (a.Driver == "builtin" ? "api" : "cli") == source &&
                    a.ProviderId == provider;
                var byProvider = running.Where(s => s.SourceKind == source && s.ProviderId == provider).ToArray();
                if (Used(c) >= c.MaxConcurrent || byProvider.Length + external.Count(Matches) >= model.ProviderMaxConcurrent ||
                    byProvider.Count(s => s.ModelId == name) + external.Count(a => Matches(a) && a.ModelId == name) >= model.MaxConcurrent)
                {
                    full = true;
                    continue;
                }
                var resident = fleet.Where(a => a.Lifecycle == "Resident" && a.BoundTaskId == null && Matches(a) &&
                    a.ModelId == name && (requested == null || requested == a.AgentId) &&
                    (stage.StageKey != "verify" || !string.Equals(a.AgentId, author, StringComparison.OrdinalIgnoreCase))).ToArray();
                var agent = mode == "always_spawn_task_bound" ? null : resident
                    .Where(a => a.Online && a.Status == "idle" && !busy.Contains(a.AgentId))
                    .OrderBy(a => preferences.IndexOf(a.AgentId) is var pos && pos >= 0 ? pos : int.MaxValue)
                    .ThenBy(a => a.AgentId, StringComparer.Ordinal).FirstOrDefault();
                if (agent == null && (requested != null || mode == "reuse_resident_only"))
                {
                    full |= resident.Length > 0 || requested == null;
                    continue;
                }
                var run = StageStorage.Id();
                var agentId = agent?.AgentId ?? WorkspaceAgentFileService.CrewId(
                    new(ws, TaskInstructionEnvelope.FromSystemId, null), task.TaskId, run, 0);
                return stage with
                {
                    AgentId = agentId, TaskBound = agent == null, PoolId = id, MemberId = member.MemberId,
                    GlobalPool = global, SourceKind = source, ProviderId = provider, ModelId = name,
                    ModelParameters = c.Parameters, AttemptedMembers = [.. attempted, member.MemberId],
                    RunId = run, StartedAtUtc = now, WaitingReason = null, Status = "running"
                };
            }
            int Used(ModelPoolCandidate c) => occupied.Count(s => s.MemberId == c.Member.MemberId);
            bool OffPeak(ModelPoolCandidate c) => (c.Model.PriceWindows ?? []).Any(w =>
                ProviderModelExecutionWindowResolver.InOffPeakWindow(w, now));
        }
        throw full ? new StageException("stage.agent_busy", 409) : new StageException("stage.model_tier_forbidden");
    }

    // Preference is confined to the authorized pools. Explicit agent selection,
    // independent review, provider availability, capacity and retry restrictions still apply.
    internal static IEnumerable<string> ByPurpose(TaskStage stage, string title, bool retry)
    {
        if (retry) return stage.AllowedPoolIds;
        var complex = new[] { "架构", "疑难", "根因", "architecture", "root cause" }
            .Any(term => title.Contains(term, StringComparison.OrdinalIgnoreCase));
        var preferred = stage.StageKey switch
        {
            "verify" => "pool_reviewer",
            "plan" => "pool_reasoning",
            "research" when complex => "pool_reasoning",
            "research" => "pool_lightweight",
            _ => null
        };
        return stage.AllowedPoolIds.OrderByDescending(id => id == preferred)
            .ThenByDescending(id => stage.StageKey == "verify" && id == "pool_reasoning");
    }

    private IEnumerable<ModelPoolCandidate> Ordered(ModelPool pool, ModelPoolCandidate[] members, string ws,
        Func<ModelPoolCandidate, int> used, Func<ModelPoolCandidate, bool> offPeak)
    {
        if (members.Length < 2) return members;
        if (pool.RoutingStrategy == "least_busy") return members.OrderBy(c => (double)used(c) / c.MaxConcurrent);
        if (pool.RoutingStrategy == "cost_first")
            return members.OrderByDescending(offPeak)
                .ThenBy(c => c.Model.InputPrice + c.Model.OutputPrice ?? decimal.MaxValue);
        if (pool.RoutingStrategy != "weighted_rr") return members;
        var tick = rotations.AddOrUpdate((ws, pool.PoolId), 0, (_, previous) => previous + 1);
        var offset = tick % members.Sum(c => (long)c.Member.Weight);
        var start = 0;
        while (offset >= members[start].Member.Weight) offset -= members[start++].Member.Weight;
        return members.Skip(start).Concat(members.Take(start));
    }
}
