using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Plugins;

public enum PluginLoadStatus
{
    Discovered,
    ManifestInvalid,
    ManifestOnly,
}

public sealed record PluginCatalogEntry
{
    public required string PluginId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required PluginLoadStatus Status { get; init; }
    public string StatusReason { get; init; } = string.Empty;
    public string ManifestPath { get; init; } = string.Empty;
    public IReadOnlyList<ToolDescriptor> Tools { get; init; } = [];
}

public sealed record PluginPackageInstallResult(
    string PluginId,
    string Name,
    string Version,
    bool RequiresRestart,
    string Message);

public sealed class PluginPackageValidationException : Exception
{
    public PluginPackageValidationException(string message) : base(message)
    {
    }
}

public sealed record PluginDiagnosticEvent
{
    public string Schema { get; init; } = "pudding-plugin-diagnostics";
    public int Version { get; init; } = 1;
    public string EventId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset OccurredAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string EventType { get; init; }
    public string? PluginId { get; init; }
    public string? PluginVersion { get; init; }
    public string? Status { get; init; }
    public string? Message { get; init; }
    public long? DurationMs { get; init; }
    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>();
}

public sealed record PluginDiagnosticsQuery(
    string? PluginId = null,
    int Limit = 50);

public interface IPluginManifestCatalog
{
    IReadOnlyList<PluginCatalogEntry> ListPlugins();
    void Reload();
}

public interface IPluginPackageInstaller
{
    Task<PluginPackageInstallResult> InstallAsync(Stream packageStream, string fileName, CancellationToken ct);
}

public interface IPluginDiagnosticsReader
{
    IReadOnlyList<PluginDiagnosticEvent> ListRecent(PluginDiagnosticsQuery query);
}
