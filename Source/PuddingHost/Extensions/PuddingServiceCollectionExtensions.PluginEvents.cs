using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingPlatform;
using PuddingPlatform.Services.Eventing;

namespace PuddingAgent.Services;

/// <summary>
/// CORE plugin workspace-event composition: committed outbox workspace events are dispatched by the existing
/// <see cref="PluginEventDispatchWorker"/> through the real plugin manager, alongside pipeline triggers.
/// </summary>
public static partial class PuddingServiceCollectionExtensions
{
    public static void AddPluginWorkspaceEvents(WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("Pudding:EventDispatch").Get<EventDispatchOptions>() ?? new();
        builder.Services.AddOutboxSignals(options);
        if (options.Enabled)
        {
            builder.Services.AddHostedService<PlatformEventDispatchHostedService>();
            builder.Services.AddHostedService<TaskOwnerWakeupWorker>();
        }
        builder.Services.AddCommittedEvents();
        builder.Services.TryAddSingleton<IWorkspacePluginEventTarget, HostWorkspacePluginEventTarget>();
        builder.Services.AddPluginEventDelivery();
        builder.Services.TryAddSingleton<IActivePluginSubscriptionSource, HostActivePluginSubscriptionSource>();
        builder.Services.TryAddSingleton<PluginSubscriptionLifecycle>();
    }
}
