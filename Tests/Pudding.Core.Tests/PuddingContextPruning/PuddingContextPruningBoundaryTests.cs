using Pudding.TestCommon;

namespace PuddingContextPruningTests;

/// <summary>
/// S3/S4 边界断言（组件化交付规程 §3 S3/S4）。
/// <para>
/// <c>PuddingContextPruningTests</c> 的全部价值在于它能**脱离宿主**跑：不加载
/// Roslyn / MSBuild / <c>PuddingRuntime</c> / <c>PuddingHost</c> / <c>PuddingAgent</c> /
/// <c>PuddingPlatform</c> / <c>PuddingCodeIntelligence</c> / <c>PuddingCodeIndex</c>。
/// 这正是「不重启宿主即可开发调试」成立的前提。
/// </para>
/// <para>
/// 这些断言是**可证伪**的：<c>Boundary_Detector_Flags_Forbidden_Names</c> 是探针自检，
/// 探针本身失明时它会先红；真正的取红见 <c>temp/s1-mutation-evidence.md</c>
/// （临时加一条指向 <c>PuddingRuntime</c> 的引用必须让本套件变红）。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingContextPruning")]
public sealed class PuddingContextPruningBoundaryTests
{
    /// <summary>本组件永远不得依赖的上层程序集（精确名或前缀 + "."）。</summary>
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent",
        "PuddingPlatform",
        "PuddingCodeIntelligence",
        "PuddingCodeIndex"
    ];

    /// <summary>刻意隔离的重型依赖：一旦混进来就不再是「独立可测」的组件。</summary>
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build"
    ];

    /// <summary>被测组件。</summary>
    private const string ComponentAssemblyName = "PuddingContextPruning";

    /// <summary>
    /// 探针自检：绿断言只有再配一个能红的探针才有意义，否则「0 违规」可能只是「过滤器坏了」。
    /// </summary>
    [TestMethod]
    public void Boundary_Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            "PuddingContextPruning",
            "PuddingContextPruningTests",
            "MSTest.TestFramework",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "PuddingCodeIntelligence",
            "PuddingRuntime.Services",
            "PuddingHost",
            "PuddingAgent",
            "PuddingPlatform",
            "PuddingCodeIndex"
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Microsoft.Build.Locator",
                "Microsoft.CodeAnalysis.CSharp",
                "PuddingAgent",
                "PuddingCodeIndex",
                "PuddingCodeIntelligence",
                "PuddingHost",
                "PuddingPlatform",
                "PuddingRuntime.Services"
            },
            flagged.ToArray(),
            "探针必须精确标出被禁程序集，且不得误伤允许的程序集");

        Assert.IsEmpty(
            FindViolations(["PuddingContextPruning", "PuddingContextPruningTests", "MSTest.TestFramework"]),
            "探针不得标记允许的程序集");
    }

    [TestMethod]
    public void Test_Process_Must_Not_Load_Forbidden_Assemblies()
    {
        var names = ProductionBoundaryVerifier.ReadProcessDependencies(typeof(PuddingContextPruningBoundaryTests).Assembly);
        Assert.Contains(ComponentAssemblyName, names);
        Assert.Contains("MSTest.TestFramework", names);
        var violations = FindViolations(names);
        Assert.IsEmpty(violations, $"Unexpected process dependencies: {string.Join(", ", violations)}");
    }

    [TestMethod]
    public void Test_Dependency_Closure_Must_Not_Contain_Forbidden_Assemblies()
    {
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies(
            ComponentAssemblyName, typeof(PuddingContextPruningBoundaryTests).Assembly);
        Assert.Contains("PuddingCore", dependencies);
        var violations = FindViolations(dependencies);
        Assert.IsEmpty(violations, $"Unexpected pruning dependencies: {string.Join(", ", violations)}");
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
        || ForbiddenAssemblyNames.Any(
            upper => string.Equals(assemblyName, upper, StringComparison.Ordinal)
                     || assemblyName.StartsWith(upper + ".", StringComparison.Ordinal));
}
