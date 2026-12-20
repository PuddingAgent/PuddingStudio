using Pudding.Components.Tests;
using Pudding.TestCommon;
using System.Reflection;

namespace PuddingSshTests;

/// <summary>
/// S4 边界断言（组件化交付规程 §3 S4；设计 §12 A4 会再加变异取红）。
/// <para>
/// <c>PuddingSsh</c> 是叶子组件：允许引用 <c>SSH.NET</c>（实现细节）与 BCL，**不得**引用任何
/// Pudding 上层程序集、EF Core、ASP.NET Core 或 Roslyn/MSBuild。边界由编译期强制，这里做运行期复核。
/// </para>
/// <para>
/// 断言可取红：<c>Boundary_Detector_Flags_Forbidden_Names</c> 是检测器自检（控制组）；
/// 临时给组件或本测试工程加一条指向 <c>PuddingRuntime</c> 的 <c>ProjectReference</c> 会让本套变红。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingSsh")]
[TestCategory("Domain.Extensions")]
public sealed class PuddingSshBoundaryTests
{
    private const string ComponentAssemblyName = "PuddingSsh";
    private const string TestAssemblyName = "PuddingSshTests";

    /// <summary>除组件自身与其测试工程外，任何 <c>Pudding*</c> 程序集都属越界。</summary>
    private static readonly string[] AllowedPuddingAssemblies = [ComponentAssemblyName, TestAssemblyName];

    /// <summary>唯一允许的第三方依赖（设计 §3）：它必须**在**闭包里，作为正向控制组。</summary>
    private const string AllowedThirdPartyAssembly = "Renci.SshNet";

    /// <summary>刻意禁止的重依赖 / 上层框架前缀。</summary>
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build",
        "Microsoft.EntityFrameworkCore",
        "Microsoft.AspNetCore",
        "OpenAI",
        "Anthropic",
        "Azure.AI",
        "Microsoft.SemanticKernel",
    ];

    [TestMethod]
    public void Boundary_Detector_Flags_Forbidden_Names()
    {
        var flagged = FindViolations(
        [
            ComponentAssemblyName,
            TestAssemblyName,
            "MSTest.TestFramework",
            "Renci.SshNet",
            "System.Text.Json",
            "PuddingRuntime.Services",
            "PuddingCore.Platform",
            "PuddingHost",
            "PuddingAgent",
            "PuddingDesktop",
            "Microsoft.EntityFrameworkCore",
            "Microsoft.AspNetCore.Http",
            "Microsoft.CodeAnalysis.CSharp",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "PuddingRuntime.Services",
                "PuddingCore.Platform",
                "PuddingHost",
                "PuddingAgent",
                "PuddingDesktop",
                "Microsoft.EntityFrameworkCore",
                "Microsoft.AspNetCore.Http",
                "Microsoft.CodeAnalysis.CSharp",
            },
            flagged.ToArray(),
            "检测器必须恰好报出越界程序集，且不误报允许项（含唯一允许的 Renci.SshNet）");

        Assert.IsEmpty(
            FindViolations([ComponentAssemblyName, TestAssemblyName, "MSTest.TestFramework", "Renci.SshNet"]),
            "检测器不得报出允许的程序集");
    }

    /// <summary>验证共享进程的宿主隔离，并检查本组件的生产依赖闭包。</summary>
    [TestMethod]
    public void Test_Process_Must_Not_Load_Forbidden_Assemblies()
    {
        ComponentAssemblySettings.VerifyProcessBoundary();
        var dependencies = ReadDependencyClosure();
        Assert.Contains("System.Runtime", dependencies);
        var violations = FindViolations(dependencies);
        Assert.IsEmpty(violations, $"Unexpected dependencies: {string.Join(", ", violations)}");
    }

    [TestMethod]
    public void Test_Dependency_Closure_Must_ContainComponent_AndNoForbiddenAssemblies()
    {
        var closure = ReadDependencyClosure();

        Assert.Contains("System.Runtime", closure);
        // NuGet 依赖闭包里是**包 ID**（SSH.NET），运行期程序集名是 Renci.SshNet —— 两个都要断言。
        Assert.Contains("SSH.NET", closure, "控制组：声明闭包必须包含 SSH.NET 包");
        Assert.DoesNotContain("MSTest.TestFramework", closure);

        var violations = FindViolations(closure);
        Assert.IsEmpty(
            violations,
            "PuddingSsh 的声明依赖闭包不得包含宿主/上层组件/重依赖，但发现：" + string.Join(", ", violations));
    }

    [TestMethod]
    public void Component_Assembly_References_Must_StayBclPlusSshNet()
    {
        var component = Assembly.Load(ComponentAssemblyName);
        var references = component.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToArray();

        Assert.IsNotEmpty(references, "控制组：组件程序集应当有元数据引用（至少 System.*）");
        Assert.Contains(AllowedThirdPartyAssembly, references, "控制组：组件应当引用 SSH.NET（传输适配）");

        var violations = FindViolations(references);
        Assert.IsEmpty(
            violations,
            "SSH 组件的元数据引用只能有 BCL + SSH.NET，但发现：" + string.Join(", ", violations));
    }

    /// <summary>检查测试套件直接引用该组件，并验证组件自身的传递依赖。</summary>
    [TestMethod]
    public void TestProject_MustOnlyReferenceTheComponent()
    {
        ComponentAssemblySettings.VerifyComponent("PuddingSsh");
    }

    private static IReadOnlyList<string> FindViolations(IEnumerable<string> assemblyNames) =>
        assemblyNames
            .Where(n => !string.IsNullOrEmpty(n))
            .Where(IsForbidden)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    private static bool IsForbidden(string assemblyName)
    {
        if (ForbiddenAssemblyPrefixes.Any(p => assemblyName.StartsWith(p, StringComparison.Ordinal)))
        {
            return true;
        }

        if (!assemblyName.StartsWith("Pudding", StringComparison.Ordinal))
        {
            return false;
        }

        return !AllowedPuddingAssemblies.Any(
            allowed => string.Equals(assemblyName, allowed, StringComparison.Ordinal)
                       || assemblyName.StartsWith(allowed + ".", StringComparison.Ordinal));
    }

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingSsh", typeof(PuddingSshBoundaryTests).Assembly);
}
