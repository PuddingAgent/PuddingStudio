using Pudding.Retrieval.Tests;
using Pudding.TestCommon;

namespace PuddingRetrievalEvalTests;

/// <summary>
/// S3/S4 boundary assertions for the evaluation component (组件化交付规程 §3 S3/S4, ADR-089 §6).
/// <para>
/// The value of <c>PuddingRetrievalEval</c> is that it is a leaf: it can be built and tested with no
/// host, and it observes retrieval engines only through <c>ISearchProbe</c>. If this component ever
/// referenced a retrieval engine (or a host layer), that design would be gone — so the boundary is
/// asserted here and the detector itself is checked against a positive control.
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRetrievalEval")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingRetrievalEvalBoundaryTests
{
    /// <summary>Exact upper-layer / engine assembly names this test process must never depend on.</summary>
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingAgent",
        "PuddingCodeIndex",
        "PuddingCodeIntelligence",
        "PuddingFullTextIndex",
        "PuddingHost",
        "PuddingPlatform",
        "PuddingRuntime",
    ];

    /// <summary>Assembly-name prefixes of the deliberately isolated heavy dependencies.</summary>
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Lucene.Net",
        "Microsoft.Build",
        "Microsoft.CodeAnalysis",
    ];

    private const string ComponentAssemblyName = "PuddingRetrievalEval";

    /// <summary>
    /// Positive control for the detector itself: a green assertion is worthless if the filter cannot
    /// report a violation. Without this, "0 violations" could just mean "broken detector".
    /// </summary>
    [TestMethod]
    public void Boundary_Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            ComponentAssemblyName,
            "PuddingRetrievalEvalTests",
            "MSTest.TestFramework",
            "PuddingAgent",
            "PuddingCodeIndex",
            "PuddingCodeIntelligence",
            "PuddingFullTextIndex",
            "PuddingHost",
            "PuddingPlatform",
            "PuddingRuntime",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "Lucene.Net.Search",
            "Lucene.Net.Store",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Lucene.Net.Search",
                "Lucene.Net.Store",
                "Microsoft.Build.Locator",
                "Microsoft.CodeAnalysis.CSharp",
                "PuddingAgent",
                "PuddingCodeIndex",
                "PuddingCodeIntelligence",
                "PuddingFullTextIndex",
                "PuddingHost",
                "PuddingPlatform",
                "PuddingRuntime",
            },
            flagged.ToArray(),
            "the boundary detector must flag exactly the forbidden assembly names, and nothing else");

        Assert.IsEmpty(
            FindViolations([ComponentAssemblyName, "PuddingRetrievalEvalTests", "MSTest.TestFramework", "System.Text.Json"]),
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

    private static List<string> FindViolations(IEnumerable<string> assemblyNames) =>
        assemblyNames.Where(IsForbidden).OrderBy(n => n, StringComparer.Ordinal).ToList();

    private static bool IsForbidden(string assemblyName) =>
        ForbiddenAssemblyPrefixes.Any(p => assemblyName.StartsWith(p, StringComparison.Ordinal))
        || ForbiddenAssemblyNames.Any(
            upper => string.Equals(assemblyName, upper, StringComparison.Ordinal)
                     || assemblyName.StartsWith(upper + ".", StringComparison.Ordinal));

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingRetrievalEval", typeof(PuddingRetrievalEvalBoundaryTests).Assembly);
}
