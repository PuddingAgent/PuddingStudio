using PuddingAgent.Services;
using PuddingHost.Controllers;
using PuddingPlatform.Services;

namespace PuddingStudio.Api;

public static class StudioApiModule
{
    public static IMvcBuilder AddStudioApi(this IMvcBuilder mvc)
    {
        mvc.Services.AddScoped<NodeWorkspaceAccess>();
        mvc.Services.AddScoped<SubAgentPoolAdministration>();
        mvc.Services.AddScoped<DingTalkHistory>();
        return mvc.AddApplicationPart(typeof(StudioApiModule).Assembly);
    }
}
