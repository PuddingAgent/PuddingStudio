using Pudding.Retrieval.Tests;
using Pudding.TestCommon;

namespace PuddingCodeIndexTests;

/// <summary>
/// S3/S4 boundary assertions for the index component (组件化交付规程 §3 S3/S4).
/// <para>
/// The whole point of <c>PuddingCodeIndexTests</c> is that it can run <b>without</b> the upper layers:
/// no Roslyn, no MSBuild, no <c>PuddingCodeIntelligence</c> / <c>PuddingRuntime</c> / <c>PuddingHost</c> /
/// <c>PuddingAgent</c>. That is what makes "不重启宿主即可开发调试" true for this component.
/// </para>
/// <para>
/// These assertions are deliberately falsifiable — see <c>Boundary_Detector_Flags_Forbidden_Names</c>
/// (instrument self-check) plus the mutations recorded in the Slice 2 report
/// (<c>temp/s2-report.md</c>): temporarily adding a <c>ProjectReference</c> to
/// <c>PuddingCodeIntelligence</c> must turn this suite red.
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingCodeIndex")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingCodeIndexBoundaryTests
{
    /// <summary>Exact upper-layer assembly names that this test process must never depend on.</summary>
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingCodeIntelligence",
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent"
    ];

    /// <summary>Assembly-name prefixes of the deliberately isolated heavy dependencies.</summary>
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build"
    ];

    /// <summary>The one and only component this test project is allowed to reference.</summary>
    private const string ComponentAssemblyName = "PuddingCodeIndex";

    /// <summary>
    /// Self-check of the detector itself: a green boundary assertion is worthless if the detector
    /// cannot report a violation. Without this control, "0 violations" could just mean "broken filter".
    /// </summary>
    [TestMethod]
    public void Boundary_Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            "PuddingCodeIndex",
            "PuddingCodeIndexTests",
            "MSTest.TestFramework",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "PuddingCodeIntelligence",
            "PuddingRuntime.Services",
            "PuddingHost",
            "PuddingAgent"
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Microsoft.Build.Locator",
                "Microsoft.CodeAnalysis.CSharp",
                "PuddingCodeIntelligence",
                "PuddingHost",
                "PuddingRuntime.Services",
                "PuddingAgent"
            },
            flagged.ToArray(),
            "the boundary detector must flag exactly the forbidden assembly names, and nothing else");

        Assert.IsEmpty(
            FindViolations(["PuddingCodeIndex", "PuddingCodeIndexTests", "MSTest.TestFramework"]),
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
    /// The declared runtime dependency closure (<c>*.deps.json</c>) of this component must not
    /// mention Roslyn / MSBuild / upper-layer assemblies. This is the deterministic tripwire: it is
    /// produced by the SDK from the project's reference closure, so a stray
    /// <c>ProjectReference</c> cannot slip past it (unlike a purely loaded-assembly check).
    /// </summary>
    [TestMethod]
    public void Test_Dependency_Closure_Must_Not_Contain_Forbidden_Assemblies()
    {
        var closure = ReadDependencyClosure();

        Assert.Contains("PuddingRetrieval.Contracts", closure, "必须读到组件的契约依赖");

        var violations = FindViolations(closure);
        Assert.IsEmpty(
            violations,
            "the declared dependency closure of PuddingCodeIndex must not contain Roslyn/MSBuild "
            + "or upper-layer assemblies, but found: " + string.Join(", ", violations));
    }

    /// <summary>
    /// R2-A（2026-10-31）确立的依赖方向不变量：<c>PuddingCodeIndex</c>（存储/索引实现）
    /// <b>不得</b>引用检索实现 <c>PuddingRetrieval</c>。正确方向是
    /// <c>PuddingRetrieval &lt;- PuddingRetrieval.Adapters -&gt; PuddingCodeIndex</c>。
    /// <para>
    /// 为什么要有这条：把编排从 CodeIndex 搬走后，那条反向 <c>ProjectReference</c> 是
    /// <b>唯一</b>还挡在方向正确性前面的东西。没有断言，任何人补一行引用都不会有测试变红，
    /// 而编译期也不会报错（引用是允许的，只是方向错）。
    /// </para>
    /// <para>
    /// 判据用依赖闭包（<c>*.deps.json</c>）而不是运行时程序集：项目引用即使「只写不引用」
    /// 也会进闭包，而运行时反射看不见未使用的引用。
    /// </para>
    /// </summary>
    [TestMethod]
    public void Dependency_Closure_Must_Not_Contain_RetrievalImplementation()
    {
        var closure = ReadDependencyClosure();

        // 正对照：契约必须在闭包里。它不在，说明闭包读取口径错了 —— 那样下面的负断言就是空转。
        Assert.Contains(
            "PuddingRetrieval.Contracts",
            closure,
            "control: CodeIndex 依赖检索契约 PuddingRetrieval.Contracts，它必须出现在闭包里");

        Assert.DoesNotContain(
            "PuddingRetrieval",
            closure,
            "PuddingCodeIndex 不得引用检索实现 PuddingRetrieval —— 依赖方向必须是 "
            + "PuddingRetrieval <- Adapters -> CodeIndex");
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

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingCodeIndex", typeof(PuddingCodeIndexBoundaryTests).Assembly);
}
