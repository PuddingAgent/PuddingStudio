using Pudding.TestCommon;

namespace PuddingTools.Routing.Tests;

[Trait("Component", "PuddingTools.Routing")]
public sealed class RoutingBoundaryTests
{
    [Fact]
    public void ProductionClosureAndTestProcessAreHostFree()
    {
        string[] forbidden = ["PuddingAgent", "PuddingHost", "PuddingRuntime", "PuddingPlatform", "PuddingDesktop",
            "PuddingNode.Control", "PuddingNode.Protocol", "Microsoft.EntityFrameworkCore",
            "Microsoft.CodeAnalysis", "Microsoft.Build", "Microsoft.AspNetCore", "Microsoft.UI"];
        var suite = GetType().Assembly;
        var closure = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingTools.Routing", suite);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(closure, forbidden));
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(
            ProductionBoundaryVerifier.ReadProcessDependencies(suite), forbidden));
    }
}
