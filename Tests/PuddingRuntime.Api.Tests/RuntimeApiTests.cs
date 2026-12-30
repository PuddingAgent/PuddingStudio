using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using PuddingRuntime.Controllers;

public class RuntimeApiTests
{
    [Theory]
    [InlineData(typeof(RuntimeExecuteController), "api/runtime", 8)]
    [InlineData(typeof(RuntimeSessionController), "api/[controller]", 4)]
    [InlineData(typeof(NativeCapabilityController), "api/native-capability", 2)]
    [InlineData(typeof(PluginCatalogController), "api/plugins", 6)]
    [InlineData(typeof(ExecutablePluginsController), "api/tool-plugins", 5)]
    public void ManagementEndpointsKeepAdminPolicy(Type controller, string route, int actions)
    {
        Assert.Equal("admin", controller.GetCustomAttribute<AuthorizeAttribute>()?.Roles);
        Assert.Equal(route, controller.GetCustomAttribute<RouteAttribute>()?.Template);
        var endpoints = controller.GetMethods().Where(m => m.IsDefined(typeof(HttpMethodAttribute))).ToList();
        Assert.Equal(actions, endpoints.Count);
        Assert.All(endpoints, m => Assert.False(m.IsDefined(typeof(AllowAnonymousAttribute))));
    }

    [Fact]
    public void ControllerAssemblyOnlyConsumesContracts()
    {
        var references = typeof(RuntimeExecuteController).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, r => r.Name is "PuddingRuntime" or "Pudding.ToolPlugins.Runtime"
            or "PuddingMemoryEngine" or "PuddingPlatform" or "PuddingHost");
    }
}
