using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

namespace Pudding.TestCommon;

/// <summary>Inspect one production component even when many components share a test runner.</summary>
public static class ProductionBoundaryVerifier
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>Read a Source component's own closure from a shared test output.</summary>
    public static IReadOnlySet<string> ReadComponentDependencies(string component, Assembly suite)
        => ReadDependencies($"Source/{component}/{component}.csproj", Assembly.Load(component),
            Path.ChangeExtension(suite.Location, ".deps.json"));

    /// <summary>Include declared but unused dependencies as well as assemblies loaded by the runner.</summary>
    public static IReadOnlySet<string> ReadProcessDependencies(Assembly suite)
    {
        var names = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name).OfType<string>().ToHashSet(Comparer);
        names.UnionWith(suite.GetReferencedAssemblies().Select(a => a.Name).OfType<string>());
        ReadRuntimeDependencies(Path.ChangeExtension(suite.Location, ".deps.json"), suite.GetName().Name!, names);
        return names;
    }

    /// <param name="projectPath">Path to the production project, relative to the repository root or absolute.</param>
    /// <param name="assembly">The production assembly, e.g. typeof(PublicComponentType).Assembly.</param>
    /// <param name="depsPath">A production or test .deps.json containing this component.</param>
    public static IReadOnlySet<string> ReadDependencies(string projectPath, Assembly assembly, string depsPath)
    {
        var path = Path.IsPathRooted(projectPath) ? projectPath : Path.Combine(RepoLayout.Root, projectPath);
        var names = new HashSet<string>(Comparer);
        var visited = new HashSet<string>(Comparer);
        VisitProject(Path.GetFullPath(path));

        foreach (var reference in assembly.GetReferencedAssemblies())
        {
            names.Add(reference.Name!);
        }

        ReadRuntimeDependencies(depsPath, assembly.GetName().Name!, names);
        return names;

        void VisitProject(string file)
        {
            if (!visited.Add(file)) return;

            var project = XElement.Load(file);
            var assemblyName = project.Elements("PropertyGroup").Elements("AssemblyName").FirstOrDefault()?.Value
                ?? Path.GetFileNameWithoutExtension(file);
            if (visited.Count == 1 && !Comparer.Equals(assemblyName, assembly.GetName().Name))
            {
                throw new ArgumentException($"Project {file} does not produce {assembly.GetName().Name}.");
            }

            foreach (var item in project.Elements("ItemGroup").Elements())
            {
                if (item.Attribute("Include")?.Value is not { } include) continue;
                if (item.Name == "PackageReference") names.Add(include);
                if (item.Name != "ProjectReference") continue;

                var reference = Path.GetFullPath(include.Replace('\\', '/'), Path.GetDirectoryName(file)!);
                names.Add(Path.GetFileNameWithoutExtension(reference));
                VisitProject(reference);
            }
        }
    }

    // Only follow edges reachable from the production node. Sibling suites and test adapters
    // in the same output directory must not influence the result.
    private static void ReadRuntimeDependencies(string depsPath, string component, HashSet<string> names)
    {
        using var stream = File.OpenRead(depsPath);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var target = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var nodes = root.GetProperty("targets").GetProperty(target).EnumerateObject()
            .ToDictionary(node => node.Name.Split('/')[0], node => node.Value, Comparer);
        var seen = new HashSet<string>(Comparer);

        Visit(component);

        void Visit(string name)
        {
            if (!seen.Add(name)) return;
            if (!nodes.TryGetValue(name, out var node))
            {
                throw new InvalidDataException($"Missing dependency node {name} in {depsPath}.");
            }

            if (node.TryGetProperty("runtime", out var runtime))
            {
                foreach (var file in runtime.EnumerateObject())
                {
                    var id = Path.GetFileNameWithoutExtension(file.Name);
                    if (!Comparer.Equals(id, component)) names.Add(id);
                }
            }

            if (!node.TryGetProperty("dependencies", out var dependencies)) return;
            foreach (var dependency in dependencies.EnumerateObject())
            {
                names.Add(dependency.Name);
                Visit(dependency.Name);
            }
        }
    }

    /// <summary>Match an exact name or its dot-delimited children, never a lexical neighbour.</summary>
    public static string[] FindViolations(IEnumerable<string> names, params string[] forbidden)
        => names.Where(name => forbidden.Any(prefix => Comparer.Equals(name, prefix)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .Distinct(Comparer).Order(Comparer).ToArray();
}
