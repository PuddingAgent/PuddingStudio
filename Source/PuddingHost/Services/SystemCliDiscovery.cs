using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingPlatform.Services.Models;

namespace PuddingHost.Services;

/// <summary>System-wide model discovery. Do not consult or grant any user's studio-cli.json installation.</summary>
public sealed class SystemCliDiscovery : ISystemCliDiscovery
{
    public IReadOnlyList<SystemCliTool> Scan()
    {
        var node = StudioCliCatalog.ResolveNodeExecutable();
        var hasNode = Path.IsPathFullyQualified(node) && File.Exists(node);
        return LocalCliDiscovery.Scan().Select(t => new SystemCliTool(t.Driver, t.Name,
            t.Supported && hasNode, t.Executable, hasNode ? node : null)).ToArray();
    }

    public Task<IReadOnlyDictionary<string, string>> ProbeAsync(CliProvider provider, CancellationToken ct)
    {
        // Recheck before launching. Never pass client-selected process paths to the worker.
        var tool = Scan().SingleOrDefault(t => t.Driver == provider.Driver);
        if (!provider.IsEnabled || tool is not { Supported: true, Executable: not null, Node: not null } ||
            tool.Executable != provider.Executable || tool.Node != provider.Node)
            throw new ModelConfigException("工具不可用或安装位置已变化，请重新扫描并确认授权。");

        var installation = new StudioCliInstallation("", null, "", tool.Driver, tool.Executable, tool.Node,
            provider.DesktopAccount, InstallationId: provider.ProviderId);
        var launch = StudioCliCatalog.CreateLaunch(installation, "", TimeSpan.FromSeconds(30));
        return new HostedCliProcess(launch).ListModelsAsync(ct);
    }
}
