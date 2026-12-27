using Pudding.CapabilityAndDesktopCore.Tests;
using Pudding.Contracts.Desktop;
using Pudding.DesktopService;

namespace DesktopServiceTests;

/// <summary>
/// S4 边界断言：DesktopService 只依赖 Contracts + DesktopConnection；
/// UI/ASP.NET Core/宿主不得进入这条依赖路径；公共表面不泄漏 proto/UI 类型。
/// </summary>
[Trait("Component", "Pudding.DesktopService")]
public sealed class PuddingDesktopServiceBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "PuddingHost",
        "PuddingRuntime",
        "PuddingAgent",
        "PuddingDesktop",
        "Pudding.Browser",
        "Microsoft.AspNetCore",
        "Microsoft.UI",
        "Microsoft.Web.WebView2",
        "WinRT",
    ];

    private static readonly string[] ForbiddenNamespacePrefixes =
    [
        "Pudding.Rpc.Protocol",
        "Grpc",
        "Google.Protobuf",
        "Microsoft.UI",
        "Microsoft.AspNetCore",
        "Microsoft.Web",
    ];

    [Fact]
    public void ServiceAssembly_ReferencesOnlyItsDeclaredClosure()
    {
        var referenced = typeof(DesktopService).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.Empty(referenced.Where(name =>
            ForbiddenAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))));

        Assert.Contains("Pudding.Contracts", referenced);
        Assert.Contains("Pudding.DesktopConnection", referenced);
    }

    [Fact]
    public void TestProcess_DoesNotLoadUiOrServerAssemblies()
    {
        var loaded = ProductionBoundaryVerifier.ReadComponentDependencies("Pudding.DesktopService", typeof(PuddingDesktopServiceBoundaryTests).Assembly);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(loaded, ForbiddenAssemblyPrefixes));
    }

    [Fact]
    public void ServiceCsproj_DeclaresExpectedReferencesAndKeepsItsBoundaryTarget()
    {
        CapabilitySuiteBoundary.AssertProject("Pudding.DesktopService", "EnforceDesktopServiceBoundary",
            [
                @"..\Pudding.Contracts\Pudding.Contracts.csproj",
                @"..\Pudding.DesktopConnection\Pudding.DesktopConnection.csproj",
                // S5 接入（2026-10-08）：变更类后置条件与 Bridge 路径共用同一份纯逻辑组件。
                // 它是叶子级纯逻辑（只引用 Pudding.Contracts，无 UI/驱动/WebView2），
                // 不越过 EnforceDesktopServiceBoundary 的禁止项。
                @"..\PuddingBrowser.Automation\PuddingBrowser.Automation.csproj",
                // ADR-097 D3（2026-10-18）：会话授权纯规则组件（只引用 Contracts）；本层是它唯一的
                // 生产持有者，Shell/桥侧只经标量门面（BrowserSessionAdmission）调用。
                @"..\PuddingBrowser.Authorization\PuddingBrowser.Authorization.csproj",
                // 驱动策略注入（2026-10-08）：驱动的策略注入点定义在 PuddingBrowser.Abstractions（叶子，
                // 无 UI/驱动依赖）；两个浏览器宿主（WPF 归档与 WinUI Shell）都编译 BrowserWorkspaceController，
                // 因此把 Automation 策略适配进注入点的适配器必须放在双方都能引用的这一层。
                // Abstractions 是叶子，不越过 EnforceDesktopServiceBoundary 的禁止项。
                @"..\PuddingBrowser.Abstractions\PuddingBrowser.Abstractions.csproj",
            ]);
    }

    [Fact]
    public void ServiceTestsCsproj_ReferencesTheComponentAndThePureAuthorizationLeaf()
    {
        CapabilitySuiteBoundary.AssertReferences("Pudding.DesktopService", "PuddingBrowser.Authorization");
    }

    [Fact]
    public void PublicSurface_ExposesNoTransportOrUiTypes()
    {
        CapabilitySuiteBoundary.AssertPublicSurface(ForbiddenNamespacePrefixes,
            typeof(DesktopService),
            typeof(DesktopServiceOptions),
            typeof(DesktopCapabilityPolicy),
            typeof(DesktopTargetRegistry),
            typeof(DesktopTargetState),
            typeof(DesktopInteractionState),
            typeof(IDesktopUiDispatcher),
            typeof(IDesktopUiSurface));
    }
}
