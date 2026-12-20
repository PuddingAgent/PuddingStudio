using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>
/// S3/S4 boundary assertions & reverse-reference failure tests (组件化交付规程 §3 S1–S4; 设计方案 §3 & §6 M1).
/// Enforces mechanically that PuddingRealtimeAgent is a BCL-only leaf component with zero reverse
/// dependencies on host, runtime, Windows worker, speech, or other Pudding* components.
/// </summary>
[TestClass]
public sealed class RealtimeAgentBoundaryTests
{
    private const string ComponentProjectName = "PuddingRealtimeAgent";
    private const string TestProjectName = "PuddingRealtimeAgentTests";
    private const string ComponentNamespace = "PuddingRealtimeAgent";

    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingHost",
        "PuddingRuntime",
        "PuddingPlatform",
        "PuddingAgent",
        "PuddingDesktop",
        "PuddingCore",
        "PuddingSpeech",
        "PuddingGateway",
        "PuddingComputer.Connection",
        "PuddingComputer.Worker",
        "PuddingComputer.Windows",
        "PuddingComputer.UIAutomation",
        "PuddingComputer.Automation",
        "PuddingCodeIndex",
        "PuddingCodeIntelligence",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build",
        "Microsoft.AspNetCore",
        "Microsoft.EntityFrameworkCore",
        "PuddingComputer.",
    ];

    private static readonly string[] ForbiddenSourceTokens =
    [
        "System.IO",
        "System.Net",
        "System.Data",
        "System.Diagnostics.Process",
        "System.Runtime.InteropServices.DllImport",
        "LibraryImport",
        "user32.dll",
        "SendInput",
        "HttpClient",
        "File.",
        "Directory.",
        "DateTime.Now",
        "DateTime.UtcNow",
        "DateTimeOffset.Now",
        "DateTimeOffset.UtcNow",
        "Stopwatch",
        "Task.Delay",
        "Process.Start",
        "Microsoft.AspNetCore",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.EntityFrameworkCore",
    ];

    /// <summary>
    /// Detector self-check: guarantees our boundary filter actually flags reverse/forbidden dependencies
    /// so zero violations cannot come from a broken filter.
    /// </summary>
    [TestMethod]
    public void Boundary_Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            ComponentProjectName,
            TestProjectName,
            "MSTest.TestFramework",
            "PuddingHost",
            "PuddingRuntime",
            "PuddingCore",
            "PuddingSpeech",
            "PuddingComputer.Connection",
            "PuddingComputer.Worker",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.AspNetCore.Http",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Microsoft.AspNetCore.Http",
                "Microsoft.CodeAnalysis.CSharp",
                "PuddingComputer.Connection",
                "PuddingComputer.Worker",
                "PuddingCore",
                "PuddingHost",
                "PuddingRuntime",
                "PuddingSpeech",
            },
            flagged.ToArray(),
            "boundary detector must flag all forbidden host/sibling/heavy assemblies");

        Assert.IsEmpty(
            FindViolations([ComponentProjectName, TestProjectName, "MSTest.TestFramework"]),
            "boundary detector must not flag allowed assemblies");
    }

    /// <summary>S1: Leaf component must have ZERO ProjectReference and ZERO PackageReference (BCL-only).</summary>
    [TestMethod]
    public void Component_csproj_has_no_project_or_package_references()
    {
        var text = StripXmlComments(File.ReadAllText(Path.Combine(ComponentDirectory(), ComponentProjectName + ".csproj")));

        Assert.IsFalse(text.Contains("<ProjectReference", StringComparison.Ordinal),
            "PuddingRealtimeAgent must have ProjectReference = 0 (BCL-only leaf component).");
        Assert.IsFalse(text.Contains("<PackageReference", StringComparison.Ordinal),
            "PuddingRealtimeAgent must have PackageReference = 0 (BCL-only leaf component).");
    }

    /// <summary>S2: Independent test project must reference ONLY PuddingRealtimeAgent.</summary>
    [TestMethod]
    public void Test_project_references_only_the_component()
    {
        var text = StripXmlComments(File.ReadAllText(Path.Combine(TestProjectDirectory(), TestProjectName + ".csproj")));

        var references = Regex.Matches(text, @"<ProjectReference\s+Include=""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .ToArray();

        Assert.HasCount(1, references, "Test project must declare exactly 1 ProjectReference.");
        StringAssert.Contains(references[0], ComponentProjectName + ".csproj");
        Assert.IsFalse(text.Contains("<PackageReference", StringComparison.Ordinal),
            "Test csproj must not declare extra PackageReference entries beyond MSTest.Sdk.");
    }

    /// <summary>S4 reverse-reference guard: component source must never reference other Pudding* namespaces.</summary>
    [TestMethod]
    public void Component_sources_reference_only_their_own_pudding_namespace()
    {
        var offenders = new List<string>();
        foreach (var file in EnumerateComponentSources())
        {
            var text = StripComments(File.ReadAllText(file));
            foreach (Match match in Regex.Matches(text, @"using\s+(Pudding[A-Za-z0-9_.]*)\s*;"))
            {
                var referenced = match.Groups[1].Value;
                if (!referenced.Equals(ComponentNamespace, StringComparison.Ordinal)
                    && !referenced.StartsWith(ComponentNamespace + ".", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}: using {referenced};");
                }
            }
        }

        Assert.IsEmpty(offenders, "Component must not reverse-reference host or sibling namespaces: " + string.Join(", ", offenders));
    }

    /// <summary>S4 determinism & isolation guard: no wall-clock, I/O, network, Win32 input, or DI tokens in component source.</summary>
    [TestMethod]
    public void Component_sources_use_virtual_clock_and_no_host_or_io_apis()
    {
        var offenders = new List<string>();
        foreach (var file in EnumerateComponentSources())
        {
            var text = StripComments(File.ReadAllText(file));
            foreach (var token in ForbiddenSourceTokens)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(file)}: '{token}'");
            }
        }

        Assert.IsEmpty(offenders, "Component must remain pure BCL and virtual-clock driven: " + string.Join(", ", offenders));
    }

    /// <summary>Compiled assembly metadata references must be BCL-only.</summary>
    [TestMethod]
    public void Component_assembly_references_are_bcl_only()
    {
        var assembly = typeof(RealtimeSessionCoordinator).Assembly;

        var offenders = assembly.GetReferencedAssemblies()
            .Select(r => r.Name ?? string.Empty)
            .Where(name => !name.StartsWith("System", StringComparison.Ordinal)
                           && !name.Equals("netstandard", StringComparison.Ordinal)
                           && !name.Equals("mscorlib", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(offenders, "PuddingRealtimeAgent assembly must reference BCL only, found: " + string.Join(", ", offenders));
    }

    /// <summary>InternalsVisibleTo must never be opened to upper layers / host.</summary>
    [TestMethod]
    public void Component_internals_are_visible_only_to_its_test_assembly()
    {
        var assembly = typeof(RealtimeSessionCoordinator).Assembly;
        var visibleTo = assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(a => a.AssemblyName.Split(',')[0].Trim())
            .ToArray();

        CollectionAssert.AreEquivalent(new[] { TestProjectName, "Pudding.Components.Tests" }, visibleTo);
    }

    /// <summary>Public surface stays strictly inside PuddingRealtimeAgent namespace.</summary>
    [TestMethod]
    public void Component_exports_only_its_own_namespace()
    {
        var foreign = typeof(RealtimeSessionCoordinator).Assembly.GetExportedTypes()
            .Where(t => !string.Equals(t.Namespace, ComponentNamespace, StringComparison.Ordinal))
            .Select(t => t.FullName ?? t.Name)
            .ToArray();

        Assert.IsEmpty(foreign, "Exported types must stay in PuddingRealtimeAgent: " + string.Join(", ", foreign));
    }

    /// <summary>
    /// S3/S4 deterministic tripwire: *.deps.json closure and runtime AppDomain must not contain
    /// any host, Windows worker, speech, or other Pudding* assemblies.
    /// Temporarily adding a ProjectReference to PuddingCore / PuddingHost / PuddingComputer.Connection turns this red.
    /// </summary>
    [TestMethod]
    public void Dependency_closure_and_test_process_must_not_contain_forbidden_assemblies()
    {
        var closure = ReadDependencyClosure();

        // Positive controls: ensure closure reading actually worked.
        Assert.Contains(ComponentProjectName, closure, "control: closure must contain PuddingRealtimeAgent");
        Assert.Contains("MSTest.TestFramework", closure, "control: closure must contain MSTest.TestFramework");

        var closureViolations = FindViolations(closure);
        Assert.IsEmpty(
            closureViolations,
            "Declared dependency closure must not contain host/sibling/heavy assemblies: " + string.Join(", ", closureViolations));

        var unexpectedPuddingInClosure = closure
            .Where(n => n.StartsWith("Pudding", StringComparison.Ordinal))
            .Where(n => !n.Equals(ComponentProjectName, StringComparison.Ordinal)
                        && !n.Equals(TestProjectName, StringComparison.Ordinal))
            .ToArray();
        Assert.IsEmpty(
            unexpectedPuddingInClosure,
            "Dependency closure contains unexpected Pudding* assemblies: " + string.Join(", ", unexpectedPuddingInClosure));

        var loadedPudding = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name ?? string.Empty)
            .Where(n => n.StartsWith("Pudding", StringComparison.Ordinal))
            .Where(n => !n.Equals(ComponentProjectName, StringComparison.Ordinal)
                        && !n.Equals(TestProjectName, StringComparison.Ordinal))
            .ToArray();
        Assert.IsEmpty(
            loadedPudding,
            "Test process loaded unexpected Pudding* assemblies: " + string.Join(", ", loadedPudding));
    }

    /// <summary>S5 guard: Solution file registers both PuddingRealtimeAgent and PuddingRealtimeAgentTests.</summary>
    [TestMethod]
    public void Solution_file_registers_component_and_tests_in_s5()
    {
        var slnxPath = Path.Combine(RepositoryRoot(), "PuddingAgentNetwork.slnx");
        var slnx = File.ReadAllText(slnxPath);
        Assert.IsTrue(
            slnx.Contains("Source/PuddingRealtimeAgent/PuddingRealtimeAgent.csproj", StringComparison.Ordinal),
            "S5 (M2) must register Source/PuddingRealtimeAgent/PuddingRealtimeAgent.csproj in PuddingAgentNetwork.slnx.");
        Assert.IsTrue(
            slnx.Contains("Source/PuddingRealtimeAgentTests/PuddingRealtimeAgentTests.csproj", StringComparison.Ordinal),
            "S5 (M2) must register Source/PuddingRealtimeAgentTests/PuddingRealtimeAgentTests.csproj in PuddingAgentNetwork.slnx.");
    }

    private static IReadOnlyList<string> FindViolations(IEnumerable<string> assemblyNames) =>
        assemblyNames
            .Where(n => !string.IsNullOrEmpty(n))
            .Where(IsForbidden)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    private static bool IsForbidden(string assemblyName) =>
        ForbiddenAssemblyPrefixes.Any(p => assemblyName.StartsWith(p, StringComparison.Ordinal))
        || ForbiddenAssemblyNames.Any(upper =>
            string.Equals(assemblyName, upper, StringComparison.Ordinal)
            || assemblyName.StartsWith(upper + ".", StringComparison.Ordinal));

    private static IReadOnlyList<string> ReadDependencyClosure()
    {
        var assemblyName = typeof(RealtimeAgentBoundaryTests).Assembly.GetName().Name!;
        var depsPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".deps.json");
        Assert.IsTrue(File.Exists(depsPath), $"Expected SDK-generated dependency manifest at {depsPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
        var names = new SortedSet<string>(StringComparer.Ordinal) { assemblyName };

        if (document.RootElement.TryGetProperty("libraries", out var libraries))
            foreach (var library in libraries.EnumerateObject())
                names.Add(StripVersion(library.Name));

        if (document.RootElement.TryGetProperty("targets", out var targets))
            foreach (var target in targets.EnumerateObject())
                foreach (var library in target.Value.EnumerateObject())
                    names.Add(StripVersion(library.Name));

        return names.ToArray();
    }

    private static string StripVersion(string libraryKey)
    {
        var sep = libraryKey.IndexOf('/');
        return sep < 0 ? libraryKey : libraryKey[..sep];
    }

    private static IEnumerable<string> EnumerateComponentSources() =>
        Directory
            .EnumerateFiles(ComponentDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsGeneratedArtifactPath(file))
            .Where(file => !Path.GetFileName(file).EndsWith(".g.cs", StringComparison.Ordinal));

    private static bool IsGeneratedArtifactPath(string file)
    {
        var normalized = file.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/TestResults/", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripXmlComments(string source) =>
        Regex.Replace(source, @"<!--[\s\S]*?-->", " ");

    private static string StripComments(string source)
    {
        var withoutXml = StripXmlComments(source);
        var withoutBlock = Regex.Replace(withoutXml, @"/\*[\s\S]*?\*/", " ");
        return Regex.Replace(withoutBlock, @"//[^\n]*", " ");
    }

    private static string ComponentDirectory() => Path.Combine(RepositoryRoot(), "Source", ComponentProjectName);

    private static string TestProjectDirectory() => Path.Combine(RepositoryRoot(), "Source", TestProjectName);

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 14 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PuddingAgentNetwork.slnx")))
                return dir.FullName;
        }

        Assert.Fail("Cannot locate repository root above " + AppContext.BaseDirectory);
        return string.Empty;
    }
}
