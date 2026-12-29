using Pudding.TestCommon;

namespace PuddingNode.CA.Tests;

[Trait("Component", "PuddingNode.CA")]
public sealed class BoundaryTests
{
    [Fact]
    public void ProductionClosureAndTestProcessAreHostFree()
    {
        string[] forbidden = ["PuddingAgent", "PuddingHost", "PuddingRuntime", "PuddingPlatform", "PuddingDesktop",
            "Microsoft.CodeAnalysis", "Microsoft.Build", "Microsoft.AspNetCore", "Microsoft.UI"];
        var suite = GetType().Assembly;
        var closure = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingNode.CA", suite);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(closure, forbidden));
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(
            ProductionBoundaryVerifier.ReadProcessDependencies(suite), forbidden));
    }
}
