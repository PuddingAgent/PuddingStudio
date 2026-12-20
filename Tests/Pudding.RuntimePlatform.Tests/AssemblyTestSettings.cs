using Pudding.TestCommon;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]

namespace Pudding.RuntimePlatform.Tests;

[TestClass]
public sealed class RuntimePlatformAssemblySettings
{
    // Check declared dependencies before running, then catch late loads at cleanup.
    [AssemblyInitialize]
    public static void Initialize(TestContext context) => VerifyProcessBoundary();

    [AssemblyCleanup]
    public static void VerifyProcessBoundary()
    {
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(typeof(RuntimePlatformAssemblySettings).Assembly);
        var violations = ProductionBoundaryVerifier.FindViolations(names,
            "PuddingHost", "PuddingAgent", "PuddingDesktop");
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }
}
