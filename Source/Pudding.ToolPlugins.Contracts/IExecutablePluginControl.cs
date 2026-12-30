using Pudding.ToolPlugins.Contracts;

namespace Pudding.ToolPlugins.Runtime;

public sealed record PluginCatalogItem(string Id, string Version, string ContentHash, string Status,
    PluginManifest? Manifest, PluginFailure? Failure);
public sealed record PluginCatalogSnapshot(IReadOnlyList<PluginCatalogItem> Packages, bool Complete);

public sealed record PluginAuthorization(bool ExecuteApproved, IReadOnlySet<string> Capabilities, bool HooksApproved,
    bool SubscriptionsApproved = false);
public sealed record PluginActivation(string ActivationId, string PluginId, string Version, string ContentHash,
    PluginScope Scope, string State, long Revision, int? ProcessId, IReadOnlyList<string> ToolNames,
    bool HooksEnabled, PluginFailure? Failure, string ContainmentLevel = "process", bool StopWasForced = false);
public sealed record PluginDiagnostic(DateTimeOffset At, string ActivationId, PluginScope Scope, PluginFailure Failure);

public sealed record ExecutablePluginCatalog(
    PluginCatalogSnapshot Catalog, object? HostTools, IReadOnlyList<PluginActivation> Activations,
    long Revision, bool WorkerInstalled, string SdkDirectory, int CoreProcessId);

public interface IExecutablePluginControl
{
    ExecutablePluginCatalog List();
    IReadOnlyList<PluginDiagnostic> Diagnostics();
    Task<PluginPackage> ImportAsync(Stream stream, CancellationToken ct);
    Task<PluginActivation> LoadAsync(string hash, string operation, PluginScope scope,
        PluginAuthorization authorization, long? revision, CancellationToken ct);
    Task<PluginActivation> UnloadAsync(string id, PluginScope scope, long? revision, CancellationToken ct);
}
