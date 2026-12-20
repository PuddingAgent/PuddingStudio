using System.Xml.Linq;

namespace Pudding.CapabilityAndDesktopCore.Tests;

internal static class CapabilitySuiteBoundary
{
    // The suite includes both sides of the transport, but never the UI or the product host.
    internal static void AssertReferences(params string[] components)
    {
        var suite = typeof(CapabilitySuiteBoundary).Assembly;
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(suite);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(names,
            "Microsoft.CodeAnalysis", "Microsoft.Build", "Microsoft.UI", "Microsoft.Web.WebView2",
            "PuddingAgent", "PuddingHost", "PuddingRuntime", "PuddingPlatform",
            "PresentationFramework", "PresentationCore", "WinRT"));
        Assert.DoesNotContain("PuddingDesktop", names);
        var path = Path.Combine(RepoLayout.Root, "Tests", "Pudding.CapabilityAndDesktopCore.Tests",
            "Pudding.CapabilityAndDesktopCore.Tests.csproj");
        var projects = XElement.Load(path).Descendants("ProjectReference")
            .Select(item => Path.GetFileNameWithoutExtension(item.Attribute("Include")!.Value))
            .ToArray();
        foreach (var component in components)
        {
            Assert.Contains(component, projects);
            Assert.Contains(component, names);
        }
    }
}
