using Pudding.Components.Tests;
using Pudding.TestCommon;
using System.Reflection;
using PuddingDeepSeekWeb;

namespace PuddingDeepSeekWebTests;

/// <summary>
/// S3/S4 边界断言（组件化交付规程 §3）：DeepSeek Search / Fetch 协议客户端必须保持叶子身份。
/// <para>
/// 组件允许持有**协议知识**（端点 URL 常量、<c>ApiKey</c>/<c>BaseUrl</c> 字段名、<c>Bearer</c> 头格式），
/// 但不允许**直接说 HTTP**（不引用 <c>System.Net.Http</c>、不出现 <c>HttpClient</c>），也不允许依赖
/// 任何 Pudding 上层程序集。每条"什么都没违规"的绿都必须配一条能取红的正向控制，否则探测器坏了也看不出来。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingDeepSeekWeb")]
[TestCategory("Domain.Extensions")]
[DoNotParallelize]
public sealed class PuddingDeepSeekWebBoundaryTests
{
    /// <summary>禁止出现在组件引用表 / 测试进程闭包里的上层与重依赖程序集（精确名或 <c>名字.</c> 前缀）。</summary>
    private static readonly string[] ForbiddenAssemblyNames =
    [
        "PuddingRuntime",
        "PuddingHost",
        "PuddingAgent",
        "PuddingCore",
        "PuddingPlatform",
        "PuddingDesktop",
        "PuddingCodeIntelligence",
        "PuddingCodeIndex",
        "PuddingFullTextIndex",
        "PuddingMemoryEngine",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Microsoft.CodeAnalysis",
        "Microsoft.Build",
        "Microsoft.Data.Sqlite",
        "Lucene.Net",
    ];

    /// <summary>
    /// 组件源码禁止出现的 HTTP 栈 token。注意**不扫描** <c>https://</c>/<c>apiKey</c>/<c>Bearer</c>：
    /// 这些是协议知识（端点常量、字段名、鉴权头格式），把它们也禁掉等于禁掉 DeepSeek API 本身。
    /// </summary>
    private static readonly string[] ForbiddenSourceTokens =
    [
        "HttpClient",
        "HttpMessageHandler",
        "SocketsHttpHandler",
        "System.Net.Http",
    ];

    private const string ComponentAssemblyName = "PuddingDeepSeekWeb";
    private const string TestAssemblyName = "PuddingDeepSeekWebTests";

    /// <summary>探测器自检：禁用名必须恰好被标记，允许名（含本组件与测试框架）不得误报。</summary>
    [TestMethod]
    public void Detector_Flags_Forbidden_Assembly_Names()
    {
        var flagged = FindViolations(
        [
            "PuddingDeepSeekWeb",
            "PuddingDeepSeekWebTests",
            "PuddingDeepSeekWeb.Extra.Contracts", // loose "Pudding" prefix must NOT be forbidden
            "MSTest.TestFramework",
            "Microsoft.VisualStudio.TestPlatform.ObjectModel",
            "System.Runtime",
            "System.Net.Http", // the test host may load it; the component must not reference it
            "PuddingRuntime",
            "PuddingRuntime.Services",
            "PuddingHost",
            "PuddingHost.Tests",
            "PuddingAgent",
            "PuddingCore",
            "PuddingPlatform.Admin",
            "PuddingDesktop",
            "PuddingDesktop.WpfArchive",
            "PuddingCodeIntelligence",
            "PuddingCodeIndex.Services",
            "PuddingFullTextIndex",
            "PuddingMemoryEngine",
            "Microsoft.CodeAnalysis.CSharp",
            "Microsoft.Build.Locator",
            "Microsoft.Data.Sqlite",
            "Lucene.Net",
        ]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                "PuddingRuntime",
                "PuddingRuntime.Services",
                "PuddingHost",
                "PuddingHost.Tests",
                "PuddingAgent",
                "PuddingCore",
                "PuddingPlatform.Admin",
                "PuddingDesktop",
                "PuddingDesktop.WpfArchive",
                "PuddingCodeIntelligence",
                "PuddingCodeIndex.Services",
                "PuddingFullTextIndex",
                "PuddingMemoryEngine",
                "Microsoft.CodeAnalysis.CSharp",
                "Microsoft.Build.Locator",
                "Microsoft.Data.Sqlite",
                "Lucene.Net",
            },
            flagged.ToArray(),
            "the boundary detector must flag exactly the forbidden assembly names, and nothing else");

        Assert.IsEmpty(
            FindViolations(["PuddingDeepSeekWeb", TestAssemblyName, "MSTest.TestFramework", "System.Net.Http"]),
            "allowed assemblies must not be flagged");
    }

    /// <summary>源码 token 探测器自检：HTTP 栈 token 必须取红，URL / 凭据字段名 / Bearer 不得误伤。</summary>
    [TestMethod]
    public void Source_Token_Detector_Flags_Http_Client_But_Not_Protocol_Knowledge()
    {
        const string offending = """
            using System.Net.Http;
            var client = new HttpClient();
            var handler = new HttpMessageHandler();
            var sink = new SocketsHttpHandler();
            """;

        var flagged = FindForbiddenSourceTokens(offending);
        CollectionAssert.AreEquivalent(
            new[] { "HttpClient", "HttpMessageHandler", "SocketsHttpHandler", "System.Net.Http" },
            flagged.ToArray(),
            "every HTTP-stack token must be detected");

        // Positive control for the other direction: protocol knowledge is legitimate in this leaf.
        const string protocolKnowledge = """
            using System.Net;
            public const string DefaultBaseUrl = "https://api.deepseek.com";
            public required string ApiKey { get; init; }
            var authorization = "Bearer " + connection.ApiKey;
            var ok = IPAddress.TryParse(localization, out _);
            """;

        Assert.IsEmpty(
            FindForbiddenSourceTokens(protocolKnowledge),
            "endpoint URLs, ApiKey/BaseUrl field names and the Bearer header format are protocol knowledge, not HTTP-stack usage");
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

    /// <summary>组件程序集引用表：不得含上层程序集，也不得引用 HTTP 栈。</summary>
    [TestMethod]
    public void Component_Assembly_Must_Not_Reference_Upper_Layers_Or_Http_Stack()
    {
        var componentAssembly = typeof(DeepSeekWebService).Assembly;

        var referenced = componentAssembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .ToArray();

        Assert.Contains(
            "System.Runtime",
            referenced,
            "control: the component assembly must expose its reference table at all");

        var violations = FindViolations(referenced);
        Assert.IsEmpty(
            violations,
            "the component must not reference upper layers or heavy dependencies, found: "
                + string.Join(", ", violations));

        Assert.IsFalse(
            referenced.Contains("System.Net.Http", StringComparer.Ordinal),
            "the component must not reference System.Net.Http; HTTP belongs behind IDeepSeekWebTransport");
    }

    /// <summary>组件源码不得出现任何 HTTP 栈用法（URL 常量与凭据字段名允许）。</summary>
    [TestMethod]
    public void Component_Sources_Must_Not_Use_Http_Client()
    {
        var projectDirectory = FindRepositoryFile(Path.Combine("Source", ComponentAssemblyName));
        Assert.IsTrue(Directory.Exists(projectDirectory), $"expected the component directory at {projectDirectory}");

        var sources = EnumerateComponentSources(projectDirectory);
        Assert.IsNotEmpty(sources, "control: the scan must actually have files to read");
        Assert.IsTrue(
            sources.Any(path => Path.GetFileName(path) == "DeepSeekWebService.cs"),
            "control: the scan must include the service implementation");

        var offenders = new List<string>();
        foreach (var source in sources)
        {
            var flagged = FindForbiddenSourceTokens(File.ReadAllText(source));
            if (flagged.Count > 0)
                offenders.Add($"{Path.GetFileName(source)}: {string.Join(", ", flagged)}");
        }

        Assert.IsEmpty(
            offenders,
            "the component must not speak HTTP directly; offenders: " + string.Join(" | ", offenders));
    }

    /// <summary>组件 csproj 必须是叶工程：零 ProjectReference、零 PackageReference、无 InternalsVisibleTo。</summary>
    [TestMethod]
    public void Component_Csproj_Must_Declare_Zero_Project_And_Package_References()
    {
        var csprojPath = FindRepositoryFile(
            Path.Combine("Source", ComponentAssemblyName, ComponentAssemblyName + ".csproj"));
        Assert.IsTrue(File.Exists(csprojPath), $"expected the component csproj at {csprojPath}");

        var text = File.ReadAllText(csprojPath);

        Assert.IsFalse(
            text.Contains("<ProjectReference", StringComparison.OrdinalIgnoreCase),
            "the leaf component must declare no ProjectReference");
        Assert.IsFalse(
            text.Contains("<PackageReference", StringComparison.OrdinalIgnoreCase),
            "the leaf component must declare no PackageReference");
        Assert.IsFalse(
            text.Contains("InternalsVisibleTo", StringComparison.OrdinalIgnoreCase),
            "the leaf component must not open itself to another assembly; public API only");
        Assert.IsTrue(
            text.Contains("System.Net.Http", StringComparison.OrdinalIgnoreCase),
            "the component csproj must keep removing the System.Net.Http implicit using (leaf guard)");
    }

    /// <summary>检查测试套件直接引用该组件，并验证组件自身的传递依赖。</summary>
    [TestMethod]
    public void Test_Csproj_Must_Reference_Only_The_Component()
    {
        ComponentAssemblySettings.VerifyComponent("PuddingDeepSeekWeb");
    }

    private static bool IsForbidden(string assemblyName) =>
        ForbiddenAssemblyPrefixes.Any(prefix => assemblyName.StartsWith(prefix, StringComparison.Ordinal))
        || ForbiddenAssemblyNames.Any(
            upper => string.Equals(assemblyName, upper, StringComparison.Ordinal)
                     || assemblyName.StartsWith(upper + ".", StringComparison.Ordinal));

    private static List<string> FindViolations(IEnumerable<string> assemblyNames) =>
        assemblyNames
            .Where(IsForbidden)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    private static List<string> FindForbiddenSourceTokens(string text) =>
        ForbiddenSourceTokens
            .Where(token => text.Contains(token, StringComparison.Ordinal))
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToList();

    /// <summary>只扫描组件自己的源码，排除 <c>bin/</c> 与 <c>obj/</c> 下的生成文件。</summary>
    private static string[] EnumerateComponentSources(string projectDirectory)
    {
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        return Directory
            .EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
                !path.Split(separators).Any(segment => segment is "bin" or "obj"))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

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

        Assert.Fail(
            "could not locate the repository root (PuddingAgentNetwork.slnx) above " + AppContext.BaseDirectory);
        return string.Empty;
    }

    private static IReadOnlySet<string> ReadDependencyClosure() =>
        ProductionBoundaryVerifier.ReadComponentDependencies("PuddingDeepSeekWeb", typeof(PuddingDeepSeekWebBoundaryTests).Assembly);
}
