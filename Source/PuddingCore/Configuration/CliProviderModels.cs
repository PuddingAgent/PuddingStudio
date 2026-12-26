using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingCode.Configuration;

/// <summary>Model options only. Credentials, launch settings and account details belong outside this contract.</summary>
public sealed record ModelParameters
{
    public string? ReasoningEffort { get; init; }
    public string? ThinkingMode { get; init; }
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    public Dictionary<string, JsonElement>? Extra { get; init; }

    public ModelParameters Overlay(ModelParameters? overrides)
    {
        if (overrides == null) return this;
        var extra = Extra == null ? null : new Dictionary<string, JsonElement>(Extra);
        if (overrides.Extra != null)
            foreach (var (key, value) in overrides.Extra)
                (extra ??= [])[key] = value;
        return new()
        {
            ReasoningEffort = overrides.ReasoningEffort ?? ReasoningEffort,
            ThinkingMode = overrides.ThinkingMode ?? ThinkingMode,
            Temperature = overrides.Temperature ?? Temperature,
            MaxOutputTokens = overrides.MaxOutputTokens ?? MaxOutputTokens,
            Extra = extra
        };
    }
}

public sealed record CliProviderModel
{
    public required string ModelId { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public string Source { get; init; } = "manual";
    public string[] CapabilityTags { get; init; } = [];
    public int MaxConcurrent { get; init; } = 1;
    public ModelParameters? DefaultParameters { get; init; }
    public PuddingLlmPriceWindowConfig[] PriceWindows { get; init; } = [];
}

/// <summary>Administrator-only record. Executable and Node are bound to a server-discovered installation.</summary>
public sealed record CliProvider
{
    public required string ProviderId { get; init; }
    public required string Name { get; init; }
    public required string Driver { get; init; }
    public string? Executable { get; init; }
    public string? Node { get; init; }
    public bool DesktopAccount { get; init; }
    public bool IsEnabled { get; init; }
    public int MaxConcurrent { get; init; } = 1;
    public CliProviderModel[] Models { get; init; } = [];
    public DateTimeOffset? LastDiscoveredAtUtc { get; init; }
}

public sealed record CliProvidersConfig(List<CliProvider> Providers);

/// <summary>Allow-listed public projection. Availability is configuration/installation readiness, not a live quota check.</summary>
public sealed record UnifiedModel(
    string SourceKind, string ProviderId, string ModelId, string ProviderName, string Name,
    bool IsAvailable, IReadOnlyList<string> CapabilityTags, int ProviderMaxConcurrent, int MaxConcurrent,
    IReadOnlyList<PuddingLlmPriceWindowConfig> PriceWindows,
    [property: JsonIgnore] ModelParameters? DefaultParameters = null,
    [property: JsonIgnore] decimal? InputPrice = null,
    [property: JsonIgnore] decimal? OutputPrice = null);

public interface IUnifiedModelCatalog
{
    Task<IReadOnlyList<UnifiedModel>> ListAsync(CancellationToken ct = default);
}
