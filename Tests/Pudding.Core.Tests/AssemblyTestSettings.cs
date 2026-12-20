using Pudding.TestCommon;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]

namespace Pudding.Core.Tests;

[TestClass]
public sealed class CoreAssemblySettings
{
    // Check declared dependencies before running, then catch late loads at cleanup.
    [AssemblyInitialize]
    public static void Initialize(TestContext context) => VerifyProcessBoundary();

    [AssemblyCleanup]
    public static void VerifyProcessBoundary()
    {
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(typeof(CoreAssemblySettings).Assembly);
        var violations = ProductionBoundaryVerifier.FindViolations(names,
            "Microsoft.CodeAnalysis", "Microsoft.Build", "PuddingCodeIntelligence",
            "PuddingRuntime", "PuddingPlatform", "PuddingHost", "PuddingAgent", "PuddingDesktop");
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }
}
