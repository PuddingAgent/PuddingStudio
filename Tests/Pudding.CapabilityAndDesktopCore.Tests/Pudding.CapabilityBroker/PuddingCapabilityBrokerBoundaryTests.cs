using Pudding.CapabilityAndDesktopCore.Tests;
using Pudding.CapabilityBroker;
using Pudding.Contracts.Desktop;

namespace CapabilityBrokerTests;

/// <summary>
/// S4 边界断言：Core 侧 Broker 只依赖 Contracts + Rpc.Protocol；
/// 不得把 Desktop/宿主/ASP.NET Core/WinUI 拉进依赖闭包（方向是 Core → 契约，不是 Core → Desktop）。
/// </summary>
[Trait("Component", "Pudding.CapabilityBroker")]
public sealed class PuddingCapabilityBrokerBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "PuddingHost",
        "PuddingRuntime",
        "PuddingAgent",
        "PuddingDesktop",
        "Pudding.DesktopConnection",
        "Pudding.DesktopService",
        "Pudding.Browser",
        "Microsoft.AspNetCore",
        "Microsoft.UI",
        "Microsoft.Web.WebView2",
        "Grpc.AspNetCore",
    ];

    private static readonly string[] ForbiddenNamespacePrefixes =
    [
        "Microsoft.AspNetCore",
        "Microsoft.UI",
        "Microsoft.Web",
        "Pudding.DesktopConnection",
        "Pudding.DesktopService",
    ];

    [Fact]
    public void BrokerAssembly_ReferencesOnlyContractsAndTheWireProtocol()
    {
        var referenced = typeof(CapabilityBroker).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.Empty(referenced.Where(name =>
            ForbiddenAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))));

        Assert.Contains("Pudding.Contracts", referenced);
        Assert.Contains("Pudding.Rpc.Protocol", referenced);
    }

    [Fact]
    public void TestProcess_DoesNotLoadDesktopHostOrServerAssemblies()
    {
        var loaded = ProductionBoundaryVerifier.ReadComponentDependencies("Pudding.CapabilityBroker", typeof(PuddingCapabilityBrokerBoundaryTests).Assembly);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(loaded, ForbiddenAssemblyPrefixes));
    }

    [Fact]
    public void BrokerCsproj_DeclaresExpectedReferencesAndKeepsItsBoundaryTarget()
    {
        CapabilitySuiteBoundary.AssertProject("Pudding.CapabilityBroker", "EnforceCapabilityBrokerBoundary",
            [@"..\Pudding.Contracts\Pudding.Contracts.csproj", @"..\Pudding.Rpc.Protocol\Pudding.Rpc.Protocol.csproj"]);
    }

    [Fact]
    public void BrokerTestsCsproj_ReferencesExactlyOneProject()
    {
        CapabilitySuiteBoundary.AssertReferences("Pudding.CapabilityBroker");
    }

    [Fact]
    public void PublicSurface_ExposesNoUiOrHostTypes()
    {
        CapabilitySuiteBoundary.AssertPublicSurface(ForbiddenNamespacePrefixes,
            typeof(CapabilityBroker),
            typeof(CapabilityBrokerOptions),
            typeof(DesktopSession),
            typeof(DesktopCapabilityPolicy),
            typeof(IDesktopCapabilityAuthorizer),
            typeof(ICoreDesktopChannel));
    }
}
