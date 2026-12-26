using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Models;

/// <summary>Read only. No API keys, endpoints, CLI paths, account or raw discovery data in the projection.</summary>
public sealed class UnifiedModelCatalog(LlmProviderFileService api, CliProviderService cli) : IUnifiedModelCatalog
{
    public async Task<IReadOnlyList<UnifiedModel>> ListAsync(CancellationToken ct = default)
    {
        var models = new List<UnifiedModel>();
        foreach (var provider in (await api.LoadAsync(ct)).Providers)
        {
            var limit = provider.MaxConcurrentRequests ?? 50;
            foreach (var model in provider.Models)
                models.Add(new("api", provider.ProviderId, model.ModelId, provider.Name, model.Name,
                    provider.IsEnabled && !model.IsDeprecated && !model.IsEmbedding &&
                    !string.IsNullOrWhiteSpace(provider.BaseUrl) && limit > 0 && model.MaxConcurrentRequests is not <= 0,
                    model.CapabilityTags ?? [], limit, model.MaxConcurrentRequests ?? limit, model.PriceWindows ?? [],
                    new() { ReasoningEffort = model.ReasoningEffort, MaxOutputTokens = model.MaxOutputTokens },
                    model.PricePer1MInputTokens, model.PricePer1MOutputTokens));
        }

        var providers = await cli.ListAsync(ct);
        var tools = providers.Any(p => p.IsEnabled) ? cli.Scan() : [];
        foreach (var provider in providers)
        {
            var ready = provider.IsEnabled && tools.Any(tool => CliProviderService.Matches(provider, tool));
            foreach (var model in provider.Models)
                models.Add(new("cli", provider.ProviderId, model.ModelId, provider.Name, model.Name,
                    ready && model.Enabled, model.CapabilityTags ?? [], provider.MaxConcurrent, model.MaxConcurrent,
                    model.PriceWindows ?? [], model.DefaultParameters));
        }
        return models;
    }
}
