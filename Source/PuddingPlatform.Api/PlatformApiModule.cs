using Microsoft.AspNetCore.Authorization;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Controllers.External.V1;
using PuddingPlatform.Services;

namespace PuddingPlatform;

public static class PlatformApiModule
{
    public static IServiceCollection AddWorkspaceAccess(
        this IServiceCollection services,
        IConfiguration configuration,
        PuddingDataPaths dataPaths)
    {
        services.AddScoped<ScopedChatAccess>();
        services.AddScoped<ScopedChatAccessFilter>();
        services.AddSingleton<ExternalApiGateFilter>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, WorkspaceAuthorizationResultHandler>();
        services.AddAccountSecurity(configuration, dataPaths.DataRoot);
        return services.AddWorkspaceReviewReaders();
    }
}
