using PuddingConversationReadModel;
using Pudding.Components.Tests;
using Pudding.TestCommon;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace PuddingConversationReadModelTests;

/// <summary>
/// <b>S4 边界断言</b>（组件化交付规程 S2/S4；Plan §3.1 / §10.2-9）：
/// 把「叶子组件、零宿主依赖、测试进程不加载宿主」变成可失败的机械检查，而不是注释里的承诺。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingConversationReadModel")]
[TestCategory("Domain.Governance")]
public sealed class PuddingConversationReadModelBoundaryTests
{
    private const string ComponentProjectName = "PuddingConversationReadModel";
    private const string TestProjectName = "PuddingConversationReadModelTests";
    private const string ComponentNamespace = "PuddingConversationReadModel";

    private static readonly string[] ForbiddenSourceTokens =
    [
        // I/O / 网络 / 数据访问
        "System.IO",
        "System.Net",
        "System.Data",
        "System.Diagnostics",
        "System.Security",
        "File.",
        "Directory.",
        "FileStream",
        "StreamReader",
        "StreamWriter",
        "HttpClient",
        "Socket",
        "DbContext",
        "Newtonsoft",
        // ASP.NET / DI / 宿主基础设施
        "Microsoft.AspNetCore",
        "Microsoft.Extensions",
        "Microsoft.EntityFrameworkCore",
        // 时间 / 环境 / 随机性：组件必须是纯函数（时间由调用方以参数传入）
        "DateTime.Now",
        "DateTime.UtcNow",
        "DateTimeOffset.Now",
        "DateTimeOffset.UtcNow",
        "Stopwatch",
        "Environment.",
        "Guid.NewGuid",
        "new Random",
        "Task.Delay",
        "Task.Run",
        "Thread.",
        "AppContext.",
        "Assembly.",
        "Process.Start",
        "Console.",
    ];

    private static readonly string[] ForbiddenLoadedAssemblies =
    [
        "PuddingHost",
        "PuddingRuntime",
        "PuddingPlatform",
        "PuddingAgent",
        "PuddingDesktop",
        "PuddingCodeIndex",
        "PuddingCodeIntelligence",
        "PuddingPathFiltering",
        "PuddingMemoryEngine",
        "PuddingFullTextIndex",
    ];

    // ============================================================ 项目文件边界

    /// <summary>叶子项目不得有任何 ProjectReference / PackageReference（S1 / 规程 §3.1）。</summary>
    [TestMethod]
    public void Component_csproj_has_no_project_or_package_references()
    {
        var text = StripXmlComments(File.ReadAllText(Path.Combine(ComponentDirectory(), ComponentProjectName + ".csproj")));

        Assert.IsFalse(text.Contains("<ProjectReference", StringComparison.Ordinal),
            "PuddingConversationReadModel must have ProjectReference = 0");
        Assert.IsFalse(text.Contains("<PackageReference", StringComparison.Ordinal),
            "PuddingConversationReadModel must not depend on NuGet packages");
    }

    /// <summary>检查测试套件直接引用该组件，并验证组件自身的传递依赖。</summary>
    [TestMethod]
    public void Test_project_references_only_the_component()
    {
        ComponentAssemblySettings.VerifyComponent("PuddingConversationReadModel");
    }

    // ============================================================ 源码依赖边界

    /// <summary>反向依赖守卫：组件源码不得 using 任何其他 Pudding* 命名空间（只允许自身命名空间）。</summary>
    [TestMethod]
    public void Component_sources_reference_only_their_own_pudding_namespace()
    {
        var offenders = new List<string>();
        foreach (var file in EnumerateComponentSources())
        {
            var text = StripComments(File.ReadAllText(file));
            foreach (Match match in Regex.Matches(text, @"using\s+(Pudding[A-Za-z0-9_.]*)\s*;"))
            {
                var referenced = match.Groups[1].Value;
                if (!referenced.Equals(ComponentNamespace, StringComparison.Ordinal)
                    && !referenced.StartsWith(ComponentNamespace + ".", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}: using {referenced};");
                }
            }
        }

        Assert.IsEmpty(offenders, "component must not reference other components/host: " + string.Join(", ", offenders));
    }

    /// <summary>组件是纯规则：不得出现 I/O、网络、时间、环境、DI 或数据访问 token。</summary>
    [TestMethod]
    public void Component_sources_are_pure_and_io_free()
    {
        var offenders = new List<string>();
        foreach (var file in EnumerateComponentSources())
        {
            var text = StripComments(File.ReadAllText(file));
            foreach (var token in ForbiddenSourceTokens)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(file)}: '{token}'");
            }
        }

        Assert.IsEmpty(offenders, "component must stay pure/IO-free: " + string.Join(", ", offenders));
    }

    /// <summary>组件编译产物只允许引用 BCL（不得引用 Pudding* / Microsoft.* / 第三方程序集）。</summary>
    [TestMethod]
    public void Component_assembly_references_are_bcl_only()
    {
        var assembly = typeof(ConversationReadModelReducer).Assembly;

        var offenders = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => !name.StartsWith("System", StringComparison.Ordinal)
                           && !name.Equals("netstandard", StringComparison.Ordinal)
                           && !name.Equals("mscorlib", StringComparison.Ordinal))
            .ToArray();

        Assert.IsEmpty(offenders, "component assembly must only reference BCL: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// InternalsVisibleTo 只能开放给本组件的测试工程；开放给上层/宿主属于反向依赖（规程 §3.2 反例）。
    /// </summary>
    [TestMethod]
    public void Component_internals_are_visible_only_to_its_test_assembly()
    {
        var assembly = typeof(ConversationReadModelReducer).Assembly;

        var visibleTo = assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName.Split(',')[0].Trim())
            .ToArray();

        CollectionAssert.AreEquivalent(new[] { TestProjectName, "Pudding.Components.Tests" }, visibleTo);
    }

    /// <summary>组件只导出一个命名空间（冻结合同面），不得把内部实现散成第二个公共命名空间。</summary>
    [TestMethod]
    public void Component_exports_only_its_own_namespace()
    {
        var foreign = typeof(ConversationReadModelReducer).Assembly.GetExportedTypes()
            .Where(type => !string.Equals(type.Namespace, ComponentNamespace, StringComparison.Ordinal))
            .Select(type => type.FullName ?? type.Name)
            .ToArray();

        Assert.IsEmpty(foreign, "component public surface must stay in " + ComponentNamespace + ": " + string.Join(", ", foreign));
    }

    // ============================================================ 测试进程边界

    /// <summary>生产闭包不依赖其他组件，测试进程不加载宿主。</summary>
    [TestMethod]
    public void Test_process_does_not_load_host_or_other_pudding_assemblies()
    {
        ComponentAssemblySettings.VerifyProcessBoundary();
        var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingConversationReadModel", typeof(PuddingConversationReadModelBoundaryTests).Assembly);
        Assert.Contains("System.Runtime", dependencies);
        Assert.IsEmpty(ProductionBoundaryVerifier.FindViolations(dependencies, ForbiddenLoadedAssemblies));
        Assert.IsEmpty(dependencies.Where(name => name.StartsWith("Pudding", StringComparison.Ordinal)));
    }

    // ============================================================ 辅助

    private static IEnumerable<string> EnumerateComponentSources()
        => Directory
            .EnumerateFiles(ComponentDirectory(), "*.cs", SearchOption.AllDirectories)
            // 构建产物（obj/bin/TestResults）不是组件源码；即使有人用默认输出目录本地构建也不得影响纯度断言。
            .Where(file => !IsGeneratedArtifactPath(file))
            .Where(file => !Path.GetFileName(file).EndsWith(".g.cs", StringComparison.Ordinal));

    private static bool IsGeneratedArtifactPath(string file)
    {
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var normalized = file;
        foreach (var separator in separators)
            normalized = normalized.Replace(separator, '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/TestResults/", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripXmlComments(string source)
        => Regex.Replace(source, @"<!--[\s\S]*?-->", " ");

    /// <summary>注释不构成依赖，也不构成 I/O；扫描前先剥掉 XML 块注释、块注释与行注释。</summary>
    private static string StripComments(string source)
    {
        var withoutXml = StripXmlComments(source);
        var withoutBlockComments = Regex.Replace(withoutXml, @"/\*[\s\S]*?\*/", " ");
        return Regex.Replace(withoutBlockComments, @"//[^\n]*", " ");
    }

    private static string ComponentDirectory()
        => Path.Combine(RepositoryRoot(), "Source", ComponentProjectName);

    private static string RepositoryRoot() => RepoLayout.Root;
}
