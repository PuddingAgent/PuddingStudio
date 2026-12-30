using PuddingAgent.Services;
using PuddingRuntime.Services;

namespace PuddingHost.Hosting;

/// <summary>Worker selection is independent of the process mode and its parent monitor.</summary>
public enum PuddingHostProfile
{
    FullDesktopChild,
    CoreApiOnly,
    HeadlessLinux
}

internal static class HostedServiceProfiles
{
    public static PuddingHostProfile Read(IConfiguration configuration)
    {
        var profile = configuration.GetValue("Pudding:Profile", PuddingHostProfile.FullDesktopChild);
        return Enum.IsDefined(profile)
            ? profile
            : throw new InvalidOperationException("Unknown Pudding:Profile.");
    }

    // Apply after module-specific switches, before building the provider. Only the application
    // registrations belong to this range. Keep caller services, HTTP hosting, parent supervision
    // and concrete singletons (including those exposed via hosted factories) intact.
    public static void Apply(this PuddingHostProfile profile, IServiceCollection services, int start)
    {
        if (profile == PuddingHostProfile.FullDesktopChild)
            return;

        for (var i = services.Count - 1; i >= start; i--)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IHostedService) || descriptor.IsKeyedService)
                continue;

            bool enabled = profile switch
            {
                // API readiness still requires validation of the configured vault.
                PuddingHostProfile.CoreApiOnly => descriptor.ImplementationType == typeof(KeyVaultStartupValidationService),
                // A headless worker still executes tasks and delivers messages, without the
                // interactive dev-up file watcher that changes execution mode.
                PuddingHostProfile.HeadlessLinux => descriptor.ImplementationType != typeof(YoloSignalService),
                _ => throw new ArgumentOutOfRangeException(nameof(profile))
            };
            if (!enabled)
                services.RemoveAt(i);
        }
    }
}
