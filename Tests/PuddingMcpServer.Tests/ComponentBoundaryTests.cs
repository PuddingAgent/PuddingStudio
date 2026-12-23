using System.Reflection;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class ComponentBoundaryTests
{
    [TestMethod]
    public void ServerAssembly_ReferencesOnlyContractsAmongPuddingAssemblies()
    {
        var references = typeof(McpServerRuntime).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name!)
            .ToArray();
        var puddingReferences = references
            .Where(name => name.StartsWith("Pudding", StringComparison.Ordinal))
            .ToArray();

        CollectionAssert.AreEquivalent(new[] { "PuddingMcpServer.Contracts" }, puddingReferences,
            "PuddingMcpServer may only depend on its own contracts component.");
        foreach (var forbidden in new[] { "PuddingHost", "PuddingRuntime", "PuddingPlatform", "PuddingAgentHub" })
        {
            CollectionAssert.DoesNotContain(references, forbidden);
        }
    }

    [TestMethod]
    public void ContractsAssembly_ReferencesNoPuddingAssemblies()
    {
        var references = typeof(PuddingMcpServer.Contracts.McpServerOptions).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name!)
            .Where(name => name.StartsWith("Pudding", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(references, "PuddingMcpServer.Contracts must use BCL only.");
    }
}
