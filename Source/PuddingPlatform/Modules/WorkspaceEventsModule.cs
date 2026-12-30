using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingEventing;
using PuddingEventing.Contracts;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Files;

namespace PuddingPlatform;

public static class WorkspaceEventsModule
{
    public static IServiceCollection AddOutboxSignals(this IServiceCollection services, EventDispatchOptions options)
    {
        services.TryAddSingleton(options);
        services.TryAddSingleton<OutboxCommitSignal>();
        services.TryAddSingleton<IOutboxCommitSignal>(sp => sp.GetRequiredService<OutboxCommitSignal>());
        services.TryAddSingleton<PipelineTriggerOutboxConsumer>();
        return services;
    }

    public static IServiceCollection AddCommittedEvents(this IServiceCollection services)
    {
        services.TryAddSingleton<OutboxCommittedEventLog>();
        services.TryAddSingleton<ICommittedEventLog>(sp => sp.GetRequiredService<OutboxCommittedEventLog>());
        services.TryAddSingleton<SubscriptionDispatcher>();
        services.TryAddSingleton<IEventDispatchWorkspaceSource, OutboxWorkspaceSource>();
        return services;
    }

    public static IServiceCollection AddPluginEventDelivery(this IServiceCollection services)
    {
        services.TryAddSingleton<IPluginEventDeliverySink, PluginManagerEventDeliverySink>();
        services.TryAddSingleton<PluginEventDispatchWorker>();
        services.TryAddSingleton<PluginArchiveStore>();
        services.TryAddSingleton<EventOutboxUnitOfWork>();
        services.TryAddSingleton<WorkspaceArtifactService>();
        services.TryAddSingleton<PluginSubscriptionSynchronizer>();
        return services;
    }
}
