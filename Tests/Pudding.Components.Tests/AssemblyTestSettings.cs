using System.Xml.Linq;
using Pudding.TestCommon;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]

namespace Pudding.Components.Tests;

[TestClass]
public sealed class ComponentAssemblySettings
{
    internal static void VerifyComponent(string name, params string[] allowedProjects)
    {
        var suite = typeof(ComponentAssemblySettings).Assembly;
        var project = Path.Combine(RepoLayout.Root, "Tests", "Pudding.Components.Tests", "Pudding.Components.Tests.csproj");
        var references = XElement.Load(project).Descendants("ProjectReference")
            .Select(item => Path.GetFileNameWithoutExtension(item.Attribute("Include")!.Value)).ToArray();
        Assert.Contains(name, references);
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies(name, suite);
        Assert.Contains("System.Runtime", dependencies);
        CollectionAssert.AreEquivalent(allowedProjects,
            dependencies.Where(id => id.StartsWith("Pudding", StringComparison.Ordinal)).ToArray(),
            $"Unexpected component dependencies for {name}");
    }

    // Check declared dependencies before running, then catch late loads at cleanup.
    [AssemblyInitialize]
    public static void Initialize(TestContext context) => VerifyProcessBoundary();

    [AssemblyCleanup]
    public static void VerifyProcessBoundary()
    {
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(typeof(ComponentAssemblySettings).Assembly);
        var violations = ProductionBoundaryVerifier.FindViolations(names,
            "Microsoft.CodeAnalysis", "Microsoft.Build",
            "PuddingCore", "PuddingRuntime", "PuddingPlatform", "PuddingHost", "PuddingAgent", "PuddingDesktop");
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }
}
