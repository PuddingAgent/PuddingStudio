using Pudding.Retrieval.Tests;
using Pudding.TestCommon;
using PuddingIndexChunking;

namespace PuddingIndexChunkingTests;

/// <summary>
/// S3/S4 boundary assertions for the chunking component (组件化交付规程 §3 S3/S4).
/// <para>
/// The promise of <c>PuddingIndexChunking</c> is that it is a <b>leaf</b>: chunking + filtering can be
/// built and tested with no Roslyn, no MSBuild and no upper layer present, because the outline arrives
/// through a port. A green claim of "no upper layer is loaded" is worthless without a detector that can
/// report a violation, so <c>Detector_Flags_Forbidden_Names</c> is the positive control and the
/// csproj-manifest test is the mechanical one.
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingIndexChunking")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingIndexChunkingBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingCodeIntelligence",
        "PuddingCodeIndex",
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent",
        "PuddingRetrievalEval",
        "PuddingFullTextIndex",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build",
    ];

    private const string ComponentAssemblyName = "PuddingIndexChunking";

    /// <summary>Self-check of the detector: it must flag exactly the forbidden names, and nothing else.</summary>
    [TestMethod]
    public void Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            "PuddingIndexChunking",
            "PuddingIndexChunkingTests",
            "MSTest.TestFramework",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "PuddingCodeIntelligence",
            "PuddingCodeIndex.Services",
            "PuddingRuntime.Services",
            "PuddingHost",
            "PuddingAgent",
            "PuddingRetrievalEval.Contracts",
            "PuddingFullTextIndex",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Microsoft.Build.Locator",
                "Microsoft.CodeAnalysis.CSharp",
                "PuddingCodeIntelligence",
                "PuddingCodeIndex.Services",
                "PuddingFullTextIndex",
                "PuddingHost",
                "PuddingRetrievalEval.Contracts",
                "PuddingRuntime.Services",
                "PuddingAgent",
            },
            flagged.ToArray(),
            "the boundary detector must flag exactly the forbidden assembly names, and nothing else");

        Assert.IsEmpty(
            FindViolations(["PuddingIndexChunking", "PuddingIndexChunkingTests", "MSTest.TestFramework"]),
            "the detector must not flag allowed assemblies");
    }

    /// <summary>检查当前生产组件的完整依赖及共享测试进程的禁用程序集。</summary>
    [TestMethod]
    public void Test_Process_Must_Not_Load_Forbidden_Assemblies()
    {
        var dependencies = ReadDependencyClosure();
        var violations = FindViolations(dependencies);
        Assert.IsEmpty(violations, $"{ComponentAssemblyName} 引用了禁用依赖 {string.Join(", ", violations)}");
        Assert.IsTrue(File.Exists(Path.Combine(AppContext.BaseDirectory, ComponentAssemblyName + ".dll")));
        RetrievalAssemblySettings.VerifyProcessBoundary();
    }

    /// <summary>
    /// The component's own csproj must declare <c>ProjectReference = 0</c> and
    /// <c>PackageReference = 0</c> (the leaf manifest), and must keep its <c>InternalsVisibleTo</c>
    /// pointing at its own test project rather than at an upper layer (which would be a reverse
    /// dependency wearing a disguise).
    /// </summary>
    [TestMethod]
    public void Component_Manifest_Must_Stay_Leaf()
    {
        var csproj = Path.Combine(
            FindRepositoryRoot(), "Source", "PuddingIndexChunking", "PuddingIndexChunking.csproj");

        Assert.IsTrue(File.Exists(csproj), $"expected the component manifest at {csproj}");
        var text = File.ReadAllText(csproj);

        Assert.AreEqual(0, CountOccurrences(text, "<ProjectReference"), "a leaf component declares no ProjectReference");
        Assert.AreEqual(0, CountOccurrences(text, "<PackageReference"), "a leaf component declares no PackageReference");
        Assert.AreEqual(
            1,
            CountOccurrences(text, "<InternalsVisibleTo Include=\"Pudding.Retrieval.Tests\""),
            "the component opens its internals to the consolidated test suite");
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while (true)
        {
            index = text.IndexOf(needle, index, StringComparison.Ordinal);
            if (index < 0)
                return count;

            count++;
            index += needle.Length;
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PuddingAgentNetwork.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "could not locate the repository root (PuddingAgentNetwork.slnx) above " + AppContext.BaseDirectory);
    }

    private static bool IsForbidden(string assemblyName) =>
        ForbiddenAssemblyPrefixes.Any(p => assemblyName.StartsWith(p, StringComparison.Ordinal))
        || ForbiddenAssemblyNames.Any(
            upper => string.Equals(assemblyName, upper, StringComparison.Ordinal)
                     || assemblyName.StartsWith(upper + ".", StringComparison.Ordinal));

    private static List<string> FindViolations(IEnumerable<string> assemblyNames) =>
        assemblyNames
            .Where(IsForbidden)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingIndexChunking", typeof(PuddingIndexChunkingBoundaryTests).Assembly);
}
