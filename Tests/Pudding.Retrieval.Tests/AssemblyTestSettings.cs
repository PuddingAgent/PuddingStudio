using Pudding.TestCommon;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]

namespace Pudding.Retrieval.Tests;

[TestClass]
public sealed class RetrievalAssemblySettings
{
    // Check declared dependencies before running, then catch late loads at cleanup.
    [AssemblyInitialize]
    public static void Initialize(TestContext context) => VerifyProcessBoundary();

    [AssemblyCleanup]
    public static void VerifyProcessBoundary()
    {
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(typeof(RetrievalAssemblySettings).Assembly);
        var violations = ProductionBoundaryVerifier.FindViolations(names,
            "Microsoft.CodeAnalysis", "Microsoft.Build", "PuddingCodeIntelligence",
            "PuddingCore", "PuddingRuntime", "PuddingPlatform", "PuddingHost", "PuddingAgent", "PuddingDesktop");
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }
}
