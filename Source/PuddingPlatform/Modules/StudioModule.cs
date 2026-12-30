using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Runtime;

namespace PuddingPlatform;

public static class StudioModule
{
    public static IServiceCollection AddStudioCli(this IServiceCollection services)
    {
        services.AddSingleton<PuddingHost.Services.StudioCliCatalog>();
        services.TryAddSingleton<PuddingCliQuota.ICliQuotaService, PuddingCliQuota.CliQuotaService>();
        return services;
    }

    public static IServiceCollection AddHubBudgets(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ =>
        {
            var section = configuration.GetSection(PuddingHost.Services.StudioHubBudgetOptions.SectionPath);
            return new PuddingHost.Services.StudioHubBudgetOptions(
                section.GetValue<int?>("MessageBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultMessageBudget,
                section.GetValue<int?>("HopBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultHopBudget,
                section.GetValue<int?>("ManagerMessageBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultManagerMessageBudget)
                .Normalized();
        });
        services.AddSingleton<IWorkspaceCliInstallations>(sp => sp.GetRequiredService<PuddingHost.Services.StudioCliCatalog>());
        services.AddSingleton<IRuntimeBridgeBindingResolver>(sp => sp.GetRequiredService<PuddingHost.Services.StudioCliCatalog>());
        return services;
    }
}
