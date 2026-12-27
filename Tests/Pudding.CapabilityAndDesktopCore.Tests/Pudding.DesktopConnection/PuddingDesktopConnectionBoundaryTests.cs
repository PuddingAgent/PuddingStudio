using Pudding.CapabilityAndDesktopCore.Tests;
using Pudding.Contracts.Desktop;
using Pudding.DesktopConnection;

namespace DesktopConnectionTests;

/// <summary>
/// S4 边界断言：适配器只依赖 Contracts + Rpc.Protocol + Grpc.Net.Client；
/// UI/ASP.NET Core/宿主绝不能进入 Desktop 进程的这条依赖路径；
/// 执行器接缝（UI 侧）不得泄漏 proto/WinUI 类型。
/// </summary>
[Trait("Component", "Pudding.DesktopConnection")]
public sealed class PuddingDesktopConnectionBoundaryTests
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
        "Pudding.Rpc.Protocol", "Grpc", "Google.Protobuf", "Microsoft.UI", "Microsoft.AspNetCore",
    ];

    private static string ProjectDirectory => Path.Combine(RepoLayout.Root, "Source", "Pudding.DesktopConnection");

    [Fact]
    public void ConnectionAssembly_ReferencesOnlyItsDeclaredClosure()
    {
        var referenced = typeof(DesktopConnection).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        var offending = referenced
            .Where(name => ForbiddenAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(offending);
        Assert.Contains("Pudding.Contracts", referenced);
        Assert.Contains("Pudding.Rpc.Protocol", referenced);
        Assert.Contains("Grpc.Net.Client", referenced);
    }

    [Fact]
    public void TestProcess_DoesNotLoadUiOrServerAssemblies()
    {
        var loaded = ProductionBoundaryVerifier.ReadComponentDependencies("Pudding.DesktopConnection", typeof(PuddingDesktopConnectionBoundaryTests).Assembly);
        Assert.Empty(ProductionBoundaryVerifier.FindViolations(loaded, ForbiddenAssemblyPrefixes));
    }

    [Fact]
    public void ConnectionCsproj_DeclaresExpectedReferencesAndKeepsItsBoundaryTarget()
    {
        CapabilitySuiteBoundary.AssertProject("Pudding.DesktopConnection", "EnforceConnectionBoundary",
            [@"..\Pudding.Contracts\Pudding.Contracts.csproj", @"..\Pudding.Rpc.Protocol\Pudding.Rpc.Protocol.csproj"], "Grpc.Net.Client");
    }

    [Fact]
    public void ConnectionTestsCsproj_ReferencesExactlyOneProject()
    {
        CapabilitySuiteBoundary.AssertReferences("Pudding.DesktopConnection");
    }

    [Fact]
    public void ExecutorSeam_ExposesNoTransportOrUiTypes()
    {
        CapabilitySuiteBoundary.AssertPublicSurface(ForbiddenNamespacePrefixes,
            typeof(IDesktopCapabilityExecutor),
            typeof(DesktopConnectionOptions),
            typeof(DesktopCapabilityRequest),
            typeof(DesktopCapabilityResponse));
    }

    [Fact]
    public void ConnectionComponent_HasNoHandWrittenGrpcServerCode()
    {
        var sources = Directory
            .EnumerateFiles(ProjectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(sources);

        // Desktop 侧不托管服务、不映射 gRPC 服务端基类：只有客户端拨入。
        var offenders = sources
            .Where(path => File.ReadAllText(path).Contains(": DesktopCapability.DesktopCapabilityBase", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(offenders);
    }
}
