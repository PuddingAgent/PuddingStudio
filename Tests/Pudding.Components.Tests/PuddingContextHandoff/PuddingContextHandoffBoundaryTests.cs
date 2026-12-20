using Pudding.Components.Tests;
using Pudding.TestCommon;
using System.Xml.Linq;
using PuddingContextHandoff;

namespace PuddingContextHandoffTests;

[TestClass]
[TestCategory("Component.PuddingContextHandoff")]
[TestCategory("Domain.Governance")]
public sealed class PuddingContextHandoffBoundaryTests
{
    [TestMethod]
    public void ComponentAndTests_HaveOnlyAllowedDependencies()
    {
        var component = XDocument.Load(Path.Combine(RepoLayout.Root, "Source", "PuddingContextHandoff", "PuddingContextHandoff.csproj"));
        Assert.IsFalse(component.Descendants().Any(e => e.Name.LocalName is "ProjectReference" or "PackageReference"));
        ComponentAssemblySettings.VerifyComponent("PuddingContextHandoff");
        var names = typeof(HandoffStore).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToArray();
        Assert.Contains("System.Runtime", names);
        Assert.IsFalse(names.Any(n => n.StartsWith("Pudding", StringComparison.Ordinal)));
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "PuddingRuntime" or "PuddingHost"));
    }
}
