using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services;

internal sealed record CrewCreationOptions(string? ProviderId, string? Description,
    string? StageRunId = null, ModelParameters? ModelParameters = null);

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

    internal async Task<TaskOwnerProfileDto?> ReadTaskOwnerAsync(string ws, string taskId, string id, CancellationToken ct)
    {
        try
        {
            var agent = await CrewManifestAsync(ws, id, ct);
            if (agent == null) return null;
            var identity = Identity(agent, id);
            if (!identity.IsResident && !identity.IsBoundTo(taskId)) return null;
            var templateId = NormalizeTemplateId(agent.TemplateId);
            if (!SafeKey(templateId)) return null;
            var driver = agent.CliBinding == null ? null : agent.Crew?.Driver;
            var template = await _templateFileService.ReadLabelAsync(templateId, ct);
            var name = driver ?? template.Name ?? (templateId == "general-assistant" ? "通用助手" : templateId);
            var caps = agent.Capabilities;
            if (caps?.AllowedToolNames == null || caps.AllowedToolIds == null || agent.SkillPackageIds == null)
                return null;
            List<string> labels = [];
            if (caps.AllowTools)
            {
                if (caps.AllowedToolNames.Contains("read_file") || caps.AllowedToolIds.Contains("cap-read-file"))
                    labels.Add("读取文件");
                if (caps.AllowFileWrite) labels.Add("编辑文件");
                if (caps.AllowShellExecution) labels.Add("运行命令");
                if (caps.AllowNetworkAccess) labels.Add("访问网络");
                if (labels.Count == 0 && (caps.AllowedToolNames.Count > 0 || caps.AllowedToolIds.Count > 0))
                    labels.Add("使用工具");
            }
            if (agent.SkillPackageIds.Count > 0) labels.Add($"已加载 {agent.SkillPackageIds.Count} 项技能");
            return new(id, agent.DisplayName ?? name, identity.Lifecycle, driver ?? templateId, name,
                driver == null ? template.Description : $"通过本机的 {driver} 执行任务。",
                driver ?? agent.PreferredProviderId, agent.CliModelId ?? agent.PreferredModelId,
                labels.ToArray(), agent.ReclaimedAtUtc != null, agent.IsFrozen);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Task owner profile unavailable for task {TaskId} ({ErrorType})", taskId, ex.GetType().Name);
            return null;
        }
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

    private async Task<string> ResolveCrewOwnerAsync(CrewPrincipal who, CancellationToken ct)
    {
        // 用户身份只取自受信调用方。心跳没有 Web 用户，仅允许系统或本工作区有管理权限的常驻智能体
        // 以任务编排器为队员归属。不要回填 who.ActorId，否则可能借用个人 CLI 安装。
        if (!string.IsNullOrWhiteSpace(who.ActorId)) return who.ActorId;
        if (who.ActorId != null) throw new CrewException(CrewError.OwnerUnavailable);
        if (who.AgentId == TaskInstructionEnvelope.FromSystemId ||
            IAgentManagementGrantChecker.Allows(await CrewManifestAsync(who.WorkspaceId, who.AgentId, ct),
                IAgentManagementGrantChecker.Agents))
            return TaskInstructionEnvelope.FromSystemId;
        throw new CrewException(CrewError.OwnerUnavailable);
    }

    private async Task<AgentInstanceManifest> PrepareCrewAsync(CrewPrincipal who, string ownerId, string task, CrewWorker worker,
        string digest, CrewCreationOptions? options, CancellationToken ct)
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
        else if (worker.CliDriver != null && worker.TemplateId == null)
        {
            source = new() { TemplateId = "general-assistant" };
        }
        else
        {
            if (!SafeKey(worker.TemplateId == null ? null : NormalizeTemplateId(worker.TemplateId)))
                throw new CrewException(CrewError.InvalidRequest);
            var t = await ResolveTemplateAsync(worker.TemplateId!, ct);
            // 新工作区可能还未导入通用助手。直启只读随包预设，不改全局模板，也不绕过显式停用。
            if (t == null && (who.AgentId == TaskInstructionEnvelope.FromSystemId || options != null) &&
                worker.TemplateId == "general-assistant")
                t = (await _templateFileService.ListPresetTemplatesAsync(ct)).FirstOrDefault(p => p.TemplateId == worker.TemplateId);
            if (t is not { IsEnabled: true }) throw new CrewException(CrewError.InvalidRequest);
            source = new()
            {
                TemplateId = t.TemplateId, PreferredProviderId = t.PreferredProviderId, PreferredModelId = t.PreferredModelId,
                SystemPrompt = t.SystemPrompt, UserPromptTemplate = t.UserPromptTemplate, Runtime = t.Runtime,
                MemorySearchMode = t.MemorySearchMode, ReasoningEffort = t.ReasoningEffort, MaxRounds = t.MaxRounds,
                MaxElapsedSeconds = t.MaxElapsedSeconds, MaxToolCallsTotal = t.MaxToolCallsTotal,
                DefaultLlmProfiles = new() { Conscious = t.ConsciousProfileId, Subconscious = t.SubconsciousProfileId },
                Capabilities = ResolveInitialCapabilities(worker.CliDriver != null, null, t), SkillPackageIds = t.SelectedSkillPackageIds
            };
        }
        if (options?.StageRunId != null && worker.CliDriver != null)
        {
            // The isolated stage executor owns this launch. Never grant a personal CLI binding.
            driver = worker.CliDriver;
        }
        else if (worker.CliDriver != null)
        {
            var install = Installations(who).FirstOrDefault(i => i.Driver == worker.CliDriver)
                ?? throw new CrewException(CrewError.Forbidden);
            driver = install.Driver;
            source = source with { CliBinding = new(install.InstallationId, who.ActorId!) };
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
            Crew = new(worker.RoleTag!, driver, scopes, digest, ownerId)
                { StageRunId = options?.StageRunId, ModelParameters = options?.ModelParameters },
            Role = worker.RoleTag, ReasoningEffort = options?.ModelParameters?.ReasoningEffort ?? source.ReasoningEffort,
            MainSessionId = null, ConfigurationControl = null, ChannelIds = [], AvatarUrl = null,
#pragma warning disable CS0618
            Feishu = null,
#pragma warning restore CS0618
            Runtime = source.Runtime is { } runtime ? runtime with { PtcWorkspace = null } : null,
            SoulMdFile = null, AgentsMdFile = null, ToolsMdFile = null, BootstrapMdFile = null,
            MemoryMdFile = null, HeartbeatMdFile = null,
            Paths = new() { Config = "config", Workspace = "workspace", State = "state", Logs = "logs" },
            Description = options?.Description ?? source.Description,
            PreferredProviderId = options?.ProviderId ?? source.PreferredProviderId,
            PreferredModelId = source.CliBinding == null ? worker.ModelId ?? source.PreferredModelId : source.PreferredModelId,
            CliModelId = driver != "builtin" ? worker.ModelId ?? source.CliModelId : null,
            Capabilities = source.Capabilities with
            {
                AllowedToolIds = source.Capabilities.AllowedToolIds.Where(ExecutionOnly).ToList(),
                AllowedToolNames = source.Capabilities.AllowedToolNames.Where(ExecutionOnly).ToList()
            }
        };
    }

    internal static string CrewId(CrewPrincipal who, string task, string op, int index)
    {
        var key = ComputeSha256(JsonSerializer.Serialize(new[] { who.WorkspaceId, who.AgentId, task, op }));
        return $"crew.{key[..48]}.{index}";
    }

    internal async Task<(bool Replay, List<AgentInstanceManifest> Agents)> CreateCrewAsync(CrewPrincipal who,
        string task, string op, CrewWorker[] workers, CrewCreationOptions? options, CancellationToken ct)
    {
        var digest = ComputeSha256(options == null ? JsonSerializer.Serialize(workers) :
            JsonSerializer.Serialize(new { workers, options }));
        string Id(int index) => CrewId(who, task, op, index);
        var agents = new List<AgentInstanceManifest>();
        var created = new List<string>();
        await _writeLock.WaitAsync(ct);
        try
        {
            var ownerId = await ResolveCrewOwnerAsync(who, ct);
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
                        if (string.IsNullOrWhiteSpace(saved.Crew.OwnerId))
                            throw new CrewException(CrewError.OwnerUnavailable);
                        agents.Add(saved);
                        continue;
                    }
                    prepared ??= await PrepareCrewAsync(who, ownerId, task, worker, digest, options, ct);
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
