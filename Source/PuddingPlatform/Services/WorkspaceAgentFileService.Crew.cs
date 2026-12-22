using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services;

public sealed partial class WorkspaceAgentFileService
{
    private readonly ConcurrentDictionary<string, byte> _draining = new();
    internal bool TryDrainCrew(string id) => _draining.TryAdd(id, 0);
    internal void EndDrainCrew(string id) => _draining.TryRemove(id, out _);

    private static bool SafeKey(string? key) => !string.IsNullOrWhiteSpace(key) && key is not ("." or "..")
        && key.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !key.Contains('/') && !key.Contains('\\');

    internal async Task<AgentInstanceManifest?> CrewManifestAsync(string ws, string id, CancellationToken ct)
    {
        if (!SafeKey(ws) || !SafeKey(id) || _creating.ContainsKey(id)) return null;
        var reference = await LoadWorkspaceRefAsync(ws, id, ct);
        if (reference?.AgentInstanceId != id || reference.WorkspaceId != ws) return null;
        var manifest = await LoadInstanceManifestAsync(id, ct);
        return manifest?.AgentInstanceId == id && manifest.WorkspaceId == ws
            ? manifest with { IsEnabled = reference.IsEnabled && manifest.IsEnabled } : null;
    }

    internal async Task<List<AgentInstanceManifest>> CrewDirectoryAsync(string ws, CancellationToken ct)
    {
        var result = new List<AgentInstanceManifest>();
        var root = Path.Combine(_paths.WorkspaceRoot(ws), "agents");
        if (Directory.Exists(root))
            foreach (var dir in Directory.EnumerateDirectories(root))
                if (await CrewManifestAsync(ws, Path.GetFileName(dir), ct) is { } agent) result.Add(agent);
        return result;
    }

    private IReadOnlyList<CliInstallationOption> Installations(CrewPrincipal who) =>
        who.ActorId == null ? [] : _cliInstallations?.List(who.WorkspaceId, who.ActorId) ?? [];

    internal async Task<CrewTemplate[]> CrewTemplatesAsync(CrewPrincipal who, string kind, CancellationToken ct)
    {
        var list = new List<CrewTemplate>();
        var installations = Installations(who);
        foreach (var agent in await CrewDirectoryAsync(who.WorkspaceId, ct))
        {
            if (!Identity(agent, agent.AgentInstanceId).IsResident || !agent.IsEnabled || agent.IsFrozen) continue;
            var binding = agent.CliBinding ?? (installations.FirstOrDefault(i => i.AgentId == agent.AgentInstanceId) is { } direct
                ? new AgentCliBinding(direct.InstallationId, who.ActorId!) : null);
            if (binding == null && kind == "cli" || binding != null && kind == "builtin") continue;
            var driver = binding == null ? "builtin" : installations.FirstOrDefault(i =>
                binding.ActorId == who.ActorId && i.InstallationId == binding.InstallationId)?.Driver;
            if (driver != null)
                list.Add(new("resident", agent.AgentInstanceId, agent.DisplayName ?? agent.AgentInstanceId,
                    driver, agent.CliModelId ?? agent.PreferredModelId, agent.Role));
        }
        if (kind != "cli")
            foreach (var t in await _templateFileService.ListTemplatesAsync(true, ct))
                list.Add(new("builtin", t.TemplateId, t.Name, "builtin", t.PreferredModelId, t.Role));
        if (kind != "builtin")
            foreach (var i in installations.DistinctBy(i => i.Driver))
                list.Add(new("cli", i.Driver, i.Name, i.Driver, null, null));
        return list.ToArray();
    }

    private async Task<AgentInstanceManifest> PrepareCrewAsync(CrewPrincipal who, string task, CrewWorker worker,
        string digest, CancellationToken ct)
    {
        AgentInstanceManifest source;
        var driver = "builtin";
        if (worker.CloneFromAgentId is { } id)
        {
            source = await CrewManifestAsync(who.WorkspaceId, id, ct) ?? throw new CrewException(CrewError.Forbidden);
            if (!Identity(source, id).IsResident || !source.IsEnabled || source.IsFrozen)
                throw new CrewException(CrewError.Forbidden);
            if (source.CliBinding == null && Installations(who).FirstOrDefault(i => i.AgentId == id) is { } direct)
                source = source with { CliBinding = new(direct.InstallationId, who.ActorId!) };
            if (source.CliBinding is { } binding)
                driver = Installations(who).FirstOrDefault(i => binding.ActorId == who.ActorId &&
                    i.InstallationId == binding.InstallationId)?.Driver ?? throw new CrewException(CrewError.Forbidden);
        }
        else if (worker.CliDriver != null)
        {
            var install = Installations(who).FirstOrDefault(i => i.Driver == worker.CliDriver)
                ?? throw new CrewException(CrewError.Forbidden);
            driver = install.Driver;
            source = new() { TemplateId = "general-assistant", CliBinding = new(install.InstallationId, who.ActorId!) };
        }
        else
        {
            if (!SafeKey(worker.TemplateId == null ? null : NormalizeTemplateId(worker.TemplateId)))
                throw new CrewException(CrewError.InvalidRequest);
            var t = await ResolveTemplateAsync(worker.TemplateId!, ct);
            // 新工作区可能还未导入通用助手。直启只读随包预设，不改全局模板，也不绕过显式停用。
            if (t == null && who.AgentId == TaskInstructionEnvelope.FromSystemId && worker.TemplateId == "general-assistant")
                t = (await _templateFileService.ListPresetTemplatesAsync(ct)).FirstOrDefault(p => p.TemplateId == worker.TemplateId);
            if (t is not { IsEnabled: true }) throw new CrewException(CrewError.InvalidRequest);
            source = new()
            {
                TemplateId = t.TemplateId, PreferredProviderId = t.PreferredProviderId, PreferredModelId = t.PreferredModelId,
                SystemPrompt = t.SystemPrompt, UserPromptTemplate = t.UserPromptTemplate, Runtime = t.Runtime,
                MemorySearchMode = t.MemorySearchMode, ReasoningEffort = t.ReasoningEffort, MaxRounds = t.MaxRounds,
                MaxElapsedSeconds = t.MaxElapsedSeconds, MaxToolCallsTotal = t.MaxToolCallsTotal,
                DefaultLlmProfiles = new() { Conscious = t.ConsciousProfileId, Subconscious = t.SubconsciousProfileId },
                Capabilities = ResolveInitialCapabilities(false, null, t), SkillPackageIds = t.SelectedSkillPackageIds
            };
        }

        if (worker.ModelId is { } model && !Regex.IsMatch(model, @"\A[a-zA-Z0-9_][a-zA-Z0-9_./:+-]{0,127}\z"))
            throw new CrewException(CrewError.InvalidRequest);
        string[] scopes;
        try { scopes = TaskWritePlans.Merge(null, new(null, worker.WriteScopes, null, null))!.WriteScopes!; }
        catch (TaskStoreException) { throw new CrewException(CrewError.InvalidRequest); }

        // Inherit execution settings only. Never link a personal session, private state or a channel.
        return source with
        {
            WorkspaceId = who.WorkspaceId, Lifecycle = "TaskBound", BoundTaskId = task, ReclaimedAtUtc = null,
            Crew = new(worker.RoleTag!, driver, scopes, digest, who.ActorId), Role = worker.RoleTag,
            MainSessionId = null, ConfigurationControl = null, ChannelIds = [], AvatarUrl = null,
#pragma warning disable CS0618
            Feishu = null,
#pragma warning restore CS0618
            Runtime = source.Runtime is { } runtime ? runtime with { PtcWorkspace = null } : null,
            SoulMdFile = null, AgentsMdFile = null, ToolsMdFile = null, BootstrapMdFile = null,
            MemoryMdFile = null, HeartbeatMdFile = null,
            Paths = new() { Config = "config", Workspace = "workspace", State = "state", Logs = "logs" },
            PreferredModelId = source.CliBinding == null ? worker.ModelId ?? source.PreferredModelId : source.PreferredModelId,
            CliModelId = source.CliBinding != null ? worker.ModelId ?? source.CliModelId : null,
            Capabilities = source.Capabilities with
            {
                AllowedToolIds = source.Capabilities.AllowedToolIds.Where(ExecutionOnly).ToList(),
                AllowedToolNames = source.Capabilities.AllowedToolNames.Where(ExecutionOnly).ToList()
            }
        };
    }

    internal async Task<(bool Replay, List<AgentInstanceManifest> Agents)> CreateCrewAsync(CrewPrincipal who,
        string task, string op, CrewWorker[] workers, CancellationToken ct)
    {
        var key = ComputeSha256(JsonSerializer.Serialize(new[] { who.WorkspaceId, who.AgentId, task, op }));
        var digest = ComputeSha256(JsonSerializer.Serialize(workers));
        string Id(int index) => $"crew.{key[..48]}.{index}";
        var agents = new List<AgentInstanceManifest>();
        var created = new List<string>();
        await _writeLock.WaitAsync(ct);
        try
        {
            var replay = await LoadInstanceManifestAsync(Id(0), ct) != null;
            foreach (var worker in workers)
            {
                AgentInstanceManifest? prepared = null;
                for (var i = 1; i <= worker.Count; i++)
                {
                    var id = Id(agents.Count);
                    if (await LoadInstanceManifestAsync(id, ct) is { } saved)
                    {
                        if (saved.Crew?.RequestDigest != digest || saved.WorkspaceId != who.WorkspaceId ||
                            saved.AgentInstanceId != id || saved.BoundTaskId != task)
                            throw new CrewException(CrewError.OperationConflict);
                        agents.Add(saved);
                        continue;
                    }
                    prepared ??= await PrepareCrewAsync(who, task, worker, digest, ct);
                    agents.Add(prepared with
                    {
                        AgentInstanceId = id, DisplayName = worker.Count == 1 ? worker.Name : $"{worker.Name}#{i}"
                    });
                }
            }

            // No publication until every source and every write plan has been validated.
            foreach (var a in agents)
            {
                var id = a.AgentInstanceId;
                var root = _paths.AgentInstanceRoot(id);
                var reference = _paths.WorkspaceAgentRoot(who.WorkspaceId, id);
                if (File.Exists(_paths.WorkspaceAgentRefFile(who.WorkspaceId, id))) continue;
                if (!File.Exists(Path.Combine(root, "manifest.json")))
                {
                    if (Directory.Exists(root) || Directory.Exists(reference)) throw new CrewException(CrewError.OperationConflict);
                    _creating.TryAdd(id, 0);
                    created.Add(id);
                    Directory.CreateDirectory(_paths.AgentInstanceConfigRoot(id));
                    await AtomicFileWriter.WriteJsonAsync(Path.Combine(root, "manifest.json"), a, JsonOptions, ct);
                }
                Directory.CreateDirectory(reference);
                await AtomicFileWriter.WriteJsonAsync(Path.Combine(reference, "ref.json"), new WorkspaceAgentRef
                {
                    AgentInstanceId = id, WorkspaceId = who.WorkspaceId, AgentPath = Path.GetRelativePath(reference, root),
                    IsEnabled = true
                }, JsonOptions, ct);
            }
            return (replay, agents);
        }
        catch
        {
            foreach (var id in created)
            {
                TryDeleteDirectory(_paths.WorkspaceAgentRoot(who.WorkspaceId, id));
                TryDeleteDirectory(_paths.AgentInstanceRoot(id));
            }
            throw;
        }
        finally
        {
            foreach (var id in created) _creating.TryRemove(id, out _);
            _writeLock.Release();
        }
    }

    // Fence new submissions during drain. Never hold the manifest lock while waiting for a turn to exit.
    internal async Task<AgentInstanceManifest> SetCrewStateAsync(string ws, string id, bool frozen,
        DateTimeOffset? reclaimed, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            if (await CrewManifestAsync(ws, id, ct) is not { Lifecycle: "TaskBound" } current)
                throw new CrewException(CrewError.Forbidden);
            if (current.ReclaimedAtUtc != null) return current;
            var updated = current with
            {
                IsFrozen = frozen, ReclaimedAtUtc = reclaimed, IsEnabled = reclaimed == null && current.IsEnabled
            };
            await AtomicFileWriter.WriteJsonAsync(Path.Combine(_paths.AgentInstanceRoot(id), "manifest.json"),
                updated, JsonOptions, ct);
            return updated;
        }
        finally { _writeLock.Release(); }
    }
}
