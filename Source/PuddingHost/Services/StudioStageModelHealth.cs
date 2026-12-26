using PuddingCliQuota;
using PuddingCode.Configuration;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;

namespace PuddingHost.Services;

internal sealed class StudioStageModelHealth(IRuntimeLlmClient client, ProviderRateLimiter limiter,
    LlmProviderFileService api, CliProviderService cli, ICliQuotaService quotas) : IStageModelHealth
{
    public async Task<bool> AvailableAsync(UnifiedModel model, CancellationToken ct)
    {
        if (model.SourceKind == "api")
            return !(client is DirectLlmClient direct && direct.IsCircuitOpen(model.ProviderId)) &&
                limiter.GetStatus(model.ProviderId, model.ModelId).currentAvailable > 0 &&
                CliQuotaMapping.ToProviderBalanceSummary(api.TryGetCachedBalance(model.ProviderId))?.Balance is not <= 0;
        var provider = await cli.GetAsync(model.ProviderId, ct);
        if (!provider.IsEnabled) return false;
        if (CliQuotaService.IsAgyTool(provider.Driver) && quotas.TryGetCachedQuota("agy") is { IsAvailable: true } cached)
            return !cached.Groups.SelectMany(x => x.Limits).Any(x => x.IsDisabled ||
                x.RemainingPercent <= 0 && (x.ResetAtUtc == null || x.ResetAtUtc > DateTimeOffset.UtcNow));
        return true;
    }
}
