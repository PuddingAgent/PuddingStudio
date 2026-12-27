using Pudding.CapabilityAndDesktopCore.Tests;
using Pudding.Contracts;

namespace Pudding.ContractsTests;

/// <summary>
/// S4 边界断言（机器可验）：
/// ① Contracts 只引用 BCL；
/// ② 契约组件依赖闭包不含 UI/传输/宿主程序集；
/// ③ csproj 的 ProjectReference/PackageReference 为 0；
/// ④ 公共契约不暴露任何传输或 UI 类型。
/// </summary>
[Trait("Component", "Pudding.Contracts")]
public sealed class PuddingContractsBoundaryTests
{
    private static readonly string[] ForbiddenPrefixes = ["Pudding", "Grpc", "Google", "Microsoft", "AspNetCore", "WinUI", "WebView2"];

    private static readonly string[] ForbiddenNamespacePrefixes =
    [
        "Grpc",
        "Google.Protobuf",
        "Microsoft.AspNetCore",
        "Microsoft.UI",
        "Microsoft.Web",
        "Microsoft.Extensions",
        "System.Net.Http",
        "System.Text.Json",
    ];

    [Fact]
    public void ContractsAssembly_ReferencesOnlyBcl()
    {
        var referenced = typeof(DesktopInstanceId).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        var offending = referenced
            .Where(name => ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(offending);
        Assert.DoesNotContain(referenced, name => name.Contains("Protobuf", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TestProcess_DoesNotLoadTransportOrHostAssemblies()
    {
        var loaded = ProductionBoundaryVerifier.ReadComponentDependencies("Pudding.Contracts", typeof(PuddingContractsBoundaryTests).Assembly);

        var allowed = new[] { "Pudding.Contracts", typeof(PuddingContractsBoundaryTests).Assembly.GetName().Name };

        var offending = loaded
            .Where(name => name.StartsWith("Pudding", StringComparison.Ordinal) && !allowed.Contains(name, StringComparer.Ordinal)
                || name.StartsWith("PuddingHost", StringComparison.Ordinal)
                || name.StartsWith("PuddingRuntime", StringComparison.Ordinal)
                || name.StartsWith("Grpc", StringComparison.Ordinal)
                || name.StartsWith("Google.Protobuf", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.UI", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(offending);
    }

    [Fact]
    public void ContractsCsproj_DeclaresNoProjectOrPackageReference()
    {
        CapabilitySuiteBoundary.AssertProject("Pudding.Contracts", "EnforceContractsBoundary",
            []);
    }

    [Fact]
    public void ContractsTestsCsproj_ReferencesExactlyOneProject()
    {
        CapabilitySuiteBoundary.AssertReferences("Pudding.Contracts");
    }

    [Fact]
    public void PublicContracts_ExposeNoTransportOrUiTypes()
    {
        CapabilitySuiteBoundary.AssertPublicSurface(ForbiddenNamespacePrefixes,
            typeof(DesktopInstanceId).Assembly.GetExportedTypes());
    }
}
