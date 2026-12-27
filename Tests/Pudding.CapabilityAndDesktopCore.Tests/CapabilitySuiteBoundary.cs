using System.Reflection;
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

    internal static void AssertProject(string component, string guard,
        string[] projectReferences, params string[] packageReferences)
    {
        var path = Path.Combine(RepoLayout.Root, "Source", component, component + ".csproj");
        var project = XElement.Load(path);
        string[] Includes(string element) => project.Descendants(element)
            .Select(item => (string?)item.Attribute("Include") ?? string.Empty).ToArray();

        Assert.Equal(projectReferences, Includes("ProjectReference"));
        Assert.Equal(packageReferences, Includes("PackageReference"));
        Assert.Contains(project.Elements("Target"), target => (string?)target.Attribute("Name") == guard);
    }

    internal static void AssertPublicSurface(string[] forbiddenNamespaces, params Type[] types)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        var violations = new List<string>();
        foreach (var owner in types)
        {
            foreach (var method in owner.GetMethods(flags | BindingFlags.DeclaredOnly))
            {
                Check(method.ReturnType, method);
                foreach (var parameter in method.GetParameters())
                    Check(parameter.ParameterType, method);
            }

            foreach (var property in owner.GetProperties(flags))
                Check(property.PropertyType, property);
        }

        Assert.Empty(violations);

        void Check(Type type, MemberInfo member)
        {
            if (type.IsArray)
            {
                Check(type.GetElementType()!, member);
                return;
            }

            if (type.IsGenericType)
            {
                foreach (var argument in type.GetGenericArguments())
                    Check(argument, member);
                type = type.GetGenericTypeDefinition();
            }

            if (type.Namespace is { } ns && forbiddenNamespaces.Any(p => ns.StartsWith(p, StringComparison.Ordinal)))
                violations.Add($"{member.ReflectedType?.FullName}.{member.Name}: {type.FullName}");
        }
    }
}
