using PuddingCode.Observability;
using System.Xml.Linq;
using Pudding.TestCommon;

namespace PuddingRuntimeTests.Architecture;

/// <summary>
/// Keep runtime and platform independent of host implementations.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ArchitectureGuardTests
{
    [TestMethod]
    public void Runtime_OwnsHostMetrics_AndCannotLoadGatewayThroughProjectDependencies()
    {
        Assert.AreEqual("PuddingCore", typeof(IHostMetricsService).Assembly.GetName().Name);
        Assert.AreEqual("PuddingCore", typeof(IHostMetricsProvider).Assembly.GetName().Name);
        Assert.AreEqual("PuddingRuntime", typeof(HostMetricsService).Assembly.GetName().Name);
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies(
            "PuddingRuntime", typeof(ArchitectureGuardTests).Assembly);
        Assert.DoesNotContain("PuddingGateway", dependencies);
    }

    [TestMethod]
    public void PuddingRuntime_MustNot_Reference_PuddingPlatform()
    {
        var runtimeCsprojPath = Path.Combine(
            RepoLayout.Root,
            "Source", "PuddingRuntime", "PuddingRuntime.csproj");

        var fullPath = Path.GetFullPath(runtimeCsprojPath);
        Assert.IsTrue(File.Exists(fullPath), $"Expected PuddingRuntime.csproj at: {fullPath}");

        var doc = XDocument.Load(fullPath);
        var platformRefs = doc.Descendants("ProjectReference")
            .Where(r => r.Attribute("Include")?.Value.Contains("PuddingPlatform", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        Assert.AreEqual(0, platformRefs.Count,
            "PuddingRuntime must not reference PuddingPlatform. " +
            $"Found {platformRefs.Count} reference(s). " +
            "Move required contracts/DTOs to PuddingCore instead.");
    }

    [TestMethod]
    public void PuddingRuntime_MustNot_Contain_UsingPuddingPlatform()
    {
        var runtimeSourcePath = Path.Combine(RepoLayout.Root, "Source", "PuddingRuntime");

        var fullPath = Path.GetFullPath(runtimeSourcePath);
        Assert.IsTrue(Directory.Exists(fullPath), $"Expected PuddingRuntime directory at: {fullPath}");

        var csFiles = Directory.GetFiles(fullPath, "*.cs", SearchOption.AllDirectories);
        var violations = new List<string>();

        foreach (var file in csFiles)
        {
            var content = File.ReadAllText(file);
            if (content.Contains("using PuddingPlatform", StringComparison.Ordinal))
            {
                violations.Add(file);
            }
        }

        Assert.AreEqual(0, violations.Count,
            $"PuddingRuntime source files must not contain 'using PuddingPlatform'. " +
            $"Found {violations.Count} violation(s):\n" +
            string.Join("\n", violations.Select(v => $"  - {Path.GetFileName(v)}")));
    }

    [TestMethod]
    [TestCategory("Component.PuddingPlatform")]
    [DataRow("PuddingPlatform")]
    [DataRow("PuddingRuntime")]
    public void WorkspaceIsolation_DependsOnContractsOnly(string component)
    {
        // Integration tests use the real manager. Only inspect the production component's closure.
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies(
            component, typeof(ArchitectureGuardTests).Assembly);

        Assert.Contains("PuddingWorkspaceIsolation.Contracts", dependencies);
        Assert.DoesNotContain("PuddingWorkspaceIsolation", dependencies,
            $"{component} must let PuddingHost supply the workspace isolation implementation.");
    }
}
