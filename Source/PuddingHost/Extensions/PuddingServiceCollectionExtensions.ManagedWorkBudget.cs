using Microsoft.AspNetCore.Builder;
using PuddingPlatform;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    public static void AddManagedWorkBudgetBinding(WebApplicationBuilder builder)
    {
        builder.Services.AddManagedWorkBudget(builder.Configuration);
    }
}
