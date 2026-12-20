using Pudding.Retrieval.Tests;
using Pudding.TestCommon;
using PuddingVectorIndex;

namespace PuddingVectorIndexTests;

/// <summary>
/// S3/S4 boundary assertions for the vector-index component (组件化交付规程 §3 S3/S4, task book A1).
/// <para>
/// The promise of <c>PuddingVectorIndex</c> is that it is a <b>leaf</b>: cosine, ranking, batching and
/// dimension checks can be built and tested with no vector service, no Lucene, no database and no
/// upper layer present, because the embeddings arrive through a port. A green claim of "nothing
/// forbidden is loaded" is worthless without a detector that can report a violation, so
/// <c>Detector_Flags_Forbidden_Names</c> is the positive control and the csproj/source scans are the
/// mechanical ones.
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingVectorIndex")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingVectorIndexBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingCodeIntelligence",
        "PuddingCodeIndex",
        "PuddingIndexChunking",
        "PuddingFullTextIndex",
        "PuddingRetrievalEval",
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build",
        "Microsoft.Data.Sqlite",
        "System.Data.SqlClient",
        "System.Data.SQLite",
        "Lucene.Net",
    ];

    /// <summary>
    /// Tokens that must not appear in the component's sources: they are how "直连 HTTP" and "持
    /// apiKey/baseUrl" would actually look on disk (task book §2.1).
    /// </summary>
    private static readonly string[] ForbiddenSourceTokens =
    [
        "HttpClient",
        "System.Net.Http",
        "http://",
        "https://",
        "apiKey",
        "baseUrl",
        "Bearer",
    ];

    private const string ComponentAssemblyName = "PuddingVectorIndex";

    /// <summary>Self-check of the detector: it must flag exactly the forbidden names, and nothing else.</summary>
    [TestMethod]
    public void Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            "PuddingVectorIndex",
            "PuddingVectorIndexTests",
            "MSTest.TestFramework",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "Lucene.Net",
            "Microsoft.Data.Sqlite",
            // Framework assemblies the test host legitimately loads must NOT be flagged by a loose
            // prefix: a detector that cries wolf here would be turned off and stop asserting anything.
            "System.Data.Common",
            "System.Net.Http",
            "PuddingCodeIntelligence",
            "PuddingRuntime.Services",
            "PuddingHost",
            "PuddingAgent",
            "PuddingIndexChunking",
            "PuddingFullTextIndex",
            "PuddingRetrievalEval.Contracts",
            "PuddingCodeIndex.Services",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Lucene.Net",
                "Microsoft.Build.Locator",
                "Microsoft.CodeAnalysis.CSharp",
                "Microsoft.Data.Sqlite",
                "PuddingAgent",
                "PuddingCodeIndex.Services",
                "PuddingCodeIntelligence",
                "PuddingFullTextIndex",
                "PuddingHost",
                "PuddingIndexChunking",
                "PuddingRetrievalEval.Contracts",
                "PuddingRuntime.Services",
            },
            flagged.ToArray(),
            "the boundary detector must flag exactly the forbidden assembly names, and nothing else");

        Assert.IsEmpty(
            FindViolations(["PuddingVectorIndex", "PuddingVectorIndexTests", "MSTest.TestFramework"]),
            "the detector must not flag allowed assemblies");
    }

    /// <summary>Self-check of the source-token detector (positive control for the scan below).</summary>
    [TestMethod]
    public void Source_Token_Detector_Flags_Http_And_Secret_Tokens()
    {
        const string offending = """
            var client = new HttpClient();
            var url = "http://127.0.0.1:1234/v1";
            var key = apiKey;
            """;

        var flagged = FindForbiddenSourceTokens(offending);

        CollectionAssert.AreEquivalent(
            new[] { "HttpClient", "http://", "apiKey" },
            flagged.ToArray());

        Assert.IsEmpty(
            FindForbiddenSourceTokens("public sealed class InMemoryVectorIndex { }"),
            "clean source must not be flagged");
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

    /// <summary>The component assembly must not reference an HTTP client or a database/Lucene library.</summary>
    [TestMethod]
    public void Component_Assembly_Must_Not_Reference_Http_Database_Or_Lucene()
    {
        var componentAssembly = typeof(InMemoryVectorIndex).Assembly;

        var referenced = componentAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToArray();

        Assert.Contains(
            "System.Runtime",
            referenced,
            "control: the component assembly must expose its reference table at all");

        var violations = FindViolations(referenced);
        Assert.IsEmpty(
            violations,
            "the component must not reference HTTP/database/upper layers, found: " + string.Join(", ", violations));
    }

    /// <summary>The component's sources must not contain HTTP or credential tokens.</summary>
    [TestMethod]
    public void Component_Sources_Must_Not_Mention_Http_Or_Credentials()
    {
        var projectDirectory = FindRepositoryFile(Path.Combine("Source", ComponentAssemblyName));
        Assert.IsTrue(Directory.Exists(projectDirectory), $"expected the component directory at {projectDirectory}");

        var sources = Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories).ToArray();
        Assert.IsTrue(sources.Length > 0, "control: the scan must actually have files to read");

        var offenders = new List<string>();
        foreach (var source in sources)
        {
            var flagged = FindForbiddenSourceTokens(File.ReadAllText(source));
            if (flagged.Count > 0)
                offenders.Add($"{Path.GetFileName(source)}: {string.Join(", ", flagged)}");
        }

        Assert.IsEmpty(
            offenders,
            "the component must not speak HTTP nor hold credentials; offenders: " + string.Join(" | ", offenders));
    }

    /// <summary>
    /// The component's own csproj must declare <c>ProjectReference = 0</c> and
    /// <c>PackageReference = 0</c> — the leaf manifest (task book A1).
    /// </summary>
    [TestMethod]
    public void Component_Csproj_Must_Declare_Zero_Project_And_Package_References()
    {
        var csprojPath = FindRepositoryFile(Path.Combine("Source", ComponentAssemblyName, ComponentAssemblyName + ".csproj"));
        Assert.IsTrue(File.Exists(csprojPath), $"expected the component csproj at {csprojPath}");

        var text = File.ReadAllText(csprojPath);

        Assert.IsFalse(
            text.Contains("<ProjectReference", StringComparison.OrdinalIgnoreCase),
            "the leaf component must declare no ProjectReference");
        Assert.IsFalse(
            text.Contains("<PackageReference", StringComparison.OrdinalIgnoreCase),
            "the leaf component must declare no PackageReference (no new NuGet, no vector database)");
        Assert.IsFalse(
            text.Contains("InternalsVisibleTo", StringComparison.OrdinalIgnoreCase),
            "the leaf component must not open itself to another assembly; public API only");
    }

    /// <summary>从生产节点出发核对传递依赖，隔离同组其他组件。</summary>
    [TestMethod]
    public void Test_Csproj_Must_Reference_Only_The_Component()
    {
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingVectorIndex", typeof(PuddingVectorIndexBoundaryTests).Assembly);
        Assert.IsEmpty(dependencies.Where(name => name.StartsWith("Pudding", StringComparison.Ordinal)));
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

    private static List<string> FindForbiddenSourceTokens(string text) =>
        ForbiddenSourceTokens
            .Where(token => text.Contains(token, StringComparison.OrdinalIgnoreCase))
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToList();

    /// <summary>Walks up from the test output directory to the repository root, then resolves a relative path.</summary>
    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PuddingAgentNetwork.slnx")))
                return Path.Combine(directory.FullName, relativePath);

            directory = directory.Parent;
        }

        Assert.Fail("could not locate the repository root (PuddingAgentNetwork.slnx) above " + AppContext.BaseDirectory);
        return string.Empty;
    }

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingVectorIndex", typeof(PuddingVectorIndexBoundaryTests).Assembly);
}
