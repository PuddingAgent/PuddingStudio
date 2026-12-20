using Pudding.TestCommon;

namespace PuddingGrepTests;

/// <summary>
/// 规程 S4：边界用**运行时断言**固定，而不是靠文档约定。
/// 匹配内核一旦偷偷引用 Runtime / CodeIndex / Host，就必须当场红。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingGrep")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingGrepBoundaryTests
{
    private static readonly string[] ForbiddenPrefixes =
    [
        "PuddingRuntime",
        "PuddingCodeIndex",
        "PuddingCodeIntelligence",
        "PuddingHost",
        "PuddingAgent",
        "PuddingPlatform",
        "PuddingFullTextIndex",
    ];

    [TestMethod]
    public void GrepComponent_ReferencesOnlyItselfAndBcl()
    {
        var assembly = typeof(PuddingGrep.GrepMatcher).Assembly;
        var referenced = assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .Where(name => name.StartsWith("Pudding", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(referenced,
            "匹配内核不得引用任何 Pudding* 程序集；实际：" + string.Join(", ", referenced));
    }

    /// <summary>生产项目和输出清单中的传递依赖也必须满足组件边界。</summary>
    [TestMethod]
    public void TestProject_ReferencesOnlyTheComponent()
    {
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingGrep", typeof(PuddingGrepBoundaryTests).Assembly);
        var forbidden = dependencies.Where(name =>
            ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
        Assert.IsEmpty(forbidden, "生产闭包含有禁用依赖 " + string.Join(", ", forbidden));
    }

    /// <summary>
    /// 第二层：csproj 的 ProjectReference。运行时断言看不到「引用了但代码没用」的依赖
    /// （未使用的 ProjectReference 不进程序集引用表），声明层必须单独断言。
    /// </summary>
    [TestMethod]
    public void GrepCsproj_DeclaresNoForbiddenProjectReferences()
    {
        var csproj = GrepCsprojPath();
        Assert.IsTrue(File.Exists(csproj), "找不到 csproj：" + csproj);

        var text = File.ReadAllText(csproj);
        // 只看真正的声明行：注释里会写“零 ProjectReference”，全文匹配会误报。
        var declarations = text
            .Split('\n')
            .Where(line => line.Contains("<ProjectReference", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(declarations,
            "匹配内核 csproj 不得有任何 ProjectReference（只允许 BCL）；实际：" + string.Join(" | ", declarations));
    }

    private static string GrepCsprojPath() =>
        Path.Combine(RepoLayout.Root, "Source", "PuddingGrep", "PuddingGrep.csproj");
}
