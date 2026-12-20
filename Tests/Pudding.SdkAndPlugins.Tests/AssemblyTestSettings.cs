using Pudding.TestCommon;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]

namespace Pudding.SdkAndPlugins.Tests;

[TestClass]
public sealed class AssemblyTestSettings
{
    // Check the whole run without changing the number of migrated test cases.
    [AssemblyCleanup]
    public static void VerifyProcessBoundary()
    {
        var names = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name)
            .Concat(typeof(AssemblyTestSettings).Assembly.GetReferencedAssemblies().Select(a => a.Name))
            .OfType<string>();
        var violations = ProductionBoundaryVerifier.FindViolations(names,
            "PuddingCore", "PuddingRuntime", "PuddingPlatform", "PuddingHost", "PuddingAgent", "PuddingDesktop");
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }
}
