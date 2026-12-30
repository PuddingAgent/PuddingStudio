using Pudding.ToolPlugins.Contracts;
using Pudding.ToolPlugins.Runtime;

namespace PuddingRuntime.Services.Plugins;

internal sealed class ExecutablePluginControl(
    ExecutablePluginService plugins, HostToolContributions? host = null) : IExecutablePluginControl
{
    public ExecutablePluginCatalog List() => new(plugins.Packages.Scan(), host?.Catalog(), plugins.Manager.List(),
        plugins.Revision, File.Exists(ExecutablePluginService.WorkerPath), ExecutablePluginService.SdkDirectory,
        Environment.ProcessId);

    public IReadOnlyList<PluginDiagnostic> Diagnostics() => plugins.Manager.Diagnostics();

    public Task<PluginPackage> ImportAsync(Stream stream, CancellationToken ct) => plugins.Packages.ImportAsync(stream, ct);

    public Task<PluginActivation> LoadAsync(string hash, string operation, PluginScope scope,
        PluginAuthorization authorization, long? revision, CancellationToken ct) =>
        ToolPluginLifecycle.LoadAsync(plugins, host, hash, operation, scope, authorization, revision, ct);

    public Task<PluginActivation> UnloadAsync(string id, PluginScope scope, long? revision, CancellationToken ct) =>
        ToolPluginLifecycle.UnloadAsync(plugins, host, id, scope, revision, ct);
}
