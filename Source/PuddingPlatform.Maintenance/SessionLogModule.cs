using PuddingCode.Abstractions;
using PuddingPlatform.Services;

namespace PuddingPlatform;

public static class SessionLogModule
{
    public static IServiceCollection AddSessionLogSearch(this IServiceCollection services)
    {
        services.AddSingleton<IRawSessionLogService, RawSessionLogService>();
        return services;
    }
}
