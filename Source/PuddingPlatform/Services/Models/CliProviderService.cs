using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Models;

public sealed record SystemCliTool(string Driver, string Name, bool Supported, string? Executable, string? Node);

/// <summary>Host adapter for local discovery. No dependency on a workspace or personal CLI grant.</summary>
public interface ISystemCliDiscovery
{
    IReadOnlyList<SystemCliTool> Scan();
    Task<IReadOnlyDictionary<string, string>> ProbeAsync(CliProvider provider, CancellationToken ct);
}

public sealed class CliProviderService(PuddingDataPaths paths, ISystemCliDiscovery discovery)
{
    private readonly ModelConfigFile<CliProvidersConfig> file = new(paths.SystemConfigFile("cli.providers.json"),
        () => new([]), config =>
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config.Providers == null) throw new InvalidDataException();
            foreach (var provider in config.Providers)
            {
                if (provider == null || !ids.Add(provider.ProviderId)) throw new InvalidDataException();
                ModelPoolRules.Validate(provider);
            }
        });

    public IReadOnlyList<SystemCliTool> Scan() => discovery.Scan();

    public async Task<IReadOnlyList<CliProvider>> ListAsync(CancellationToken ct = default) =>
        (await file.ReadAsync(ct)).Providers;

    private static CliProvider Find(IEnumerable<CliProvider> providers, string id) =>
        providers.FirstOrDefault(p => p.ProviderId == id) ?? throw new KeyNotFoundException();

    public async Task<CliProvider> GetAsync(string id, CancellationToken ct = default) =>
        Find(await ListAsync(ct), id);

    internal static bool Matches(CliProvider provider, SystemCliTool tool) =>
        tool.Driver == provider.Driver && tool.Supported && tool.Executable != null &&
        tool.Executable == provider.Executable && tool.Node == provider.Node;

    // Never accept arbitrary executable or Node paths, even for an administrator.
    private CliProvider Bind(CliProvider input)
    {
        var tool = Scan().SingleOrDefault(t => t.Driver == input.Driver);
        if (tool is not { Supported: true, Executable: not null } ||
            input.Executable != null && input.Executable != tool.Executable ||
            input.Node != null && input.Node != tool.Node)
            throw new ModelConfigException("工具不可用或安装位置已变化，请重新扫描并确认授权。");
        return input with { Executable = tool.Executable, Node = tool.Node };
    }

    public async Task<CliProvider> SaveAsync(string? id, CliProvider input, CancellationToken ct = default)
    {
        ModelPoolRules.Validate(input);
        if (id != null && id != input.ProviderId) throw new ModelConfigException("提供方标识不可修改。");
        var result = await file.AccessAsync(config =>
        {
            var items = config.Providers;
            var old = id == null ? null : Find(items, id);
            if (old == null && items.Any(p => string.Equals(p.ProviderId, input.ProviderId, StringComparison.OrdinalIgnoreCase)))
                throw new ModelConfigConflictException();
            if (old != null && old.Driver != input.Driver)
                throw new ModelConfigException("工具类型不可修改，请新建提供方。");

            // Disabling must still work after uninstallation. Never rebind to a new path on disable.
            var bound = input.IsEnabled ? Bind(input) :
                input with { Executable = old?.Executable, Node = old?.Node };
            var sameInstallation = old != null && old.Executable == bound.Executable &&
                old.Node == bound.Node && old.DesktopAccount == bound.DesktopAccount;
            if (input.Models.Any(m => m.Source == "discovered" &&
                    (old == null || !old.Models.Any(o => o.Source == "discovered" && o.ModelId == m.ModelId))))
                throw new ModelConfigException("请将手工添加的模型标为手动来源。");
            // Discovery belongs to the exact installation/account. Keep custom entries when reauthorizing.
            var saved = bound with
            {
                Models = sameInstallation ? bound.Models : bound.Models.Where(m => m.Source == "manual").ToArray(),
                LastDiscoveredAtUtc = sameInstallation ? old!.LastDiscoveredAtUtc : null
            };
            if (old == null) items.Add(saved);
            else items[items.IndexOf(old)] = saved;
        }, ct);
        return Find(result.Providers, input.ProviderId);
    }

    public Task DeleteAsync(string id, CancellationToken ct = default) =>
        file.AccessAsync(config => config.Providers.Remove(Find(config.Providers, id)), ct);

    public async Task<CliProvider> RefreshAsync(string id, CancellationToken ct = default)
    {
        var provider = await GetAsync(id, ct);
        if (!provider.IsEnabled || !Scan().Any(tool => Matches(provider, tool)))
            throw new ModelConfigException("请先扫描并启用此工具。");

        // Probing may take 30 seconds. Keep other reads/writes responsive, then merge the latest edits.
        var found = await discovery.ProbeAsync(provider, ct);
        if (found.Count == 0) throw new InvalidOperationException();
        var result = await file.AccessAsync(config =>
        {
            var current = Find(config.Providers, id);
            if (!current.IsEnabled || current.Driver != provider.Driver || current.Executable != provider.Executable ||
                current.Node != provider.Node || current.DesktopAccount != provider.DesktopAccount)
                throw new ModelConfigConflictException();
            var prior = current.Models.ToDictionary(m => m.ModelId, StringComparer.OrdinalIgnoreCase);
            var merged = current.Models.Where(m => m.Source == "manual").ToList();
            foreach (var (modelId, name) in found)
            {
                if (prior.TryGetValue(modelId, out var existing))
                {
                    if (existing.Source == "discovered") merged.Add(existing);
                }
                else merged.Add(new() { ModelId = modelId, Name = string.IsNullOrWhiteSpace(name) ? modelId : name,
                    Source = "discovered" });
            }
            config.Providers[config.Providers.IndexOf(current)] = current with
            {
                Models = merged.ToArray(), LastDiscoveredAtUtc = DateTimeOffset.UtcNow
            };
        }, ct);
        return Find(result.Providers, id);
    }
}
