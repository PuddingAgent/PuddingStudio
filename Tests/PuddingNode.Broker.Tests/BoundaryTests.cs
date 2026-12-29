using Pudding.TestCommon;

namespace PuddingNode.Broker.Tests;

[Trait("Component", "PuddingNode.Broker")]
public sealed class BoundaryTests
{
    [Fact]
    public void ProductionClosureAndTestProcessAreHostFree()
    {
        string[] forbidden = ["PuddingAgent", "PuddingHost", "PuddingRuntime", "PuddingPlatform", "PuddingDesktop",
            "Microsoft.CodeAnalysis", "Microsoft.Build", "Microsoft.AspNetCore", "Microsoft.UI"];
        var suite = GetType().Assembly;
        var closure = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingNode.Broker", suite);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(closure, ["PuddingNode.CA"]));
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(closure, forbidden));
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(
            ProductionBoundaryVerifier.ReadProcessDependencies(suite), forbidden));
    }
}
