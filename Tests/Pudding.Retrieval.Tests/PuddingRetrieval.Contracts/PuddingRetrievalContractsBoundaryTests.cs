using Pudding.TestCommon;

namespace PuddingRetrieval.ContractsTests;

/// <summary>
/// 规程 S4：契约组件的边界由**两层**断言固定。
/// <para>
/// 一层是运行时程序集引用（<see cref="Contracts_ReferencesOnlyDomainContractsAndBcl"/>），
/// 二层是 **csproj 的 ProjectReference**（<see cref="ContractsCsproj_DeclaresNoForbiddenProjectReferences"/>）。
/// </para>
/// <para>
/// 为什么必须是两层：实测发现「只在 csproj 里加 ProjectReference、代码里不用」时，
/// 运行时 <c>GetReferencedAssemblies()</c> 里**看不到**那个程序集 —— 一条只做运行时检查的
/// 边界断言对「引用了但没用」完全取不到红，形同摆设。csproj 层才能抓住声明式依赖。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRetrieval.Contracts")]
[TestCategory("Domain.Retrieval")]
public sealed class PuddingRetrievalContractsBoundaryTests
{
    private static readonly string[] ForbiddenPrefixes =
    [
        "PuddingCodeIndex",
        "PuddingCodeIntelligence",
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent",
        "PuddingPlatform",
        "PuddingFullTextIndex",
        "PuddingPathFiltering",
        "PuddingGrep",
    ];

    /// <summary>契约程序集在运行时只可依赖 Domain.Contracts（BCL 之外）。</summary>
    [TestMethod]
    public void Contracts_ReferencesOnlyDomainContractsAndBcl()
    {
        var assembly = typeof(PuddingRetrieval.Contracts.RetrievalRequest).Assembly;
        var referenced = assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .Where(name => name.StartsWith("Pudding", StringComparison.Ordinal))
            .Where(name => !name.StartsWith("PuddingDomain.Contracts", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(referenced,
            "检索契约只可依赖 PuddingDomain.Contracts；实际：" + string.Join(", ", referenced));
    }

    /// <summary>
    /// 契约 csproj 的 ProjectReference 里不得出现任何被禁工程 —— 这一层抓的是
    /// 「声明了依赖但代码暂时没用」，运行时断言对此无能为力。
    /// </summary>
    [TestMethod]
    public void ContractsCsproj_DeclaresNoForbiddenProjectReferences()
    {
        var csproj = ContractsCsprojPath();
        Assert.IsTrue(File.Exists(csproj), "找不到契约 csproj：" + csproj);

        var text = File.ReadAllText(csproj);
        var forbidden = ForbiddenPrefixes
            .Where(prefix => text.Contains(prefix, StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(forbidden,
            "契约 csproj 不得声明依赖实现组件；实际出现：" + string.Join(", ", forbidden));
    }

    /// <summary>生产项目和输出清单中的传递依赖也必须满足组件边界。</summary>
    [TestMethod]
    public void TestProject_DoesNotReferenceImplementations()
    {
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingRetrieval.Contracts", typeof(PuddingRetrievalContractsBoundaryTests).Assembly);
        var forbidden = dependencies.Where(name =>
            ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
        Assert.IsEmpty(forbidden, "生产闭包含有禁用依赖 " + string.Join(", ", forbidden));
    }

    private static string ContractsCsprojPath() =>
        Path.Combine(RepoLayout.Root, "Source", "PuddingRetrieval.Contracts", "PuddingRetrieval.Contracts.csproj");
}
