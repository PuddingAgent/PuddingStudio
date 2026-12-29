using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Pudding.ToolPlugins.Runtime;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingFullTextIndex.Contracts;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Plugins;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Services;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingRuntime")]
public sealed class PtcLoopTests
{
    private static readonly PuddingDataPaths Paths = PuddingDataPaths.FromRoot(
        Path.Combine(Path.GetTempPath(), "PuddingPtc-" + Guid.NewGuid().ToString("N")));
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly ScriptedClient _model = new();
    private readonly List<string> _checks = [];
    private string Root => Path.Combine(Paths.WorkspacesRoot, _id);
    private string Manifest => Path.Combine(Paths.AgentInstanceRoot(_id), "manifest.json");
    private string Audit => Path.Combine(Paths.RuntimeRoot, "ptc", "audit",
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_id))) + ".jsonl");

    private const string Program = """
        // PRIVATE_CODE
        const dir = await tools.list_dir({path: "src", pattern: "*.cs", max_entries: 8})
        const hits = await Promise.all(dir.entries.map(async f => {
          const data = await tools.file_read({path: "src/" + f.path, head_lines: 5})
          return data.text.includes("CancellationToken") ? f.path : null
        }))
        inspect(hits.filter(Boolean))
        """;
    private static ToolCall Call(string code = Program) => new("parent", "run_code",
        JsonSerializer.Serialize(new { description = "PRIVATE_PURPOSE", code }));

    private RuntimeDispatchRequest Request => new()
    {
        WorkspaceId = _id, SessionId = _id, AgentInstanceId = _id, AgentTemplateId = "pilot",
        WorkingDirectory = Root, MessageText = "Check sample", UserId = "test", MaxRounds = 3,
        Origin = new() { FromId = "test", FromKind = "user", MessageType = "chat" },
        LlmConfig = new() { ModelId = "deepseek-chat", Protocol = "openai", MaxContextTokens = 65536 },
        LlmProfile = new() { ProviderId = "deepseek", ProfileId = "test", ModelId = "deepseek-chat" },
        ExecutionIdentity = new() { Kind = RuntimeExecutionKind.ConversationTurn, RunId = _id,
            ConversationId = _id, TraceId = "trace" },
        CapabilityPolicy = new() { AllowedToolNames = ["run_code", "file_read", "list_dir"] }
    };

    private void WriteManifest(string? mode, AgentCodeAccess? workspace = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Manifest)!);
        File.WriteAllText(Manifest, JsonSerializer.Serialize(new AgentInstanceManifest
        {
            TemplateId = "global:pilot", AgentInstanceId = _id, WorkspaceId = _id,
            Runtime = new RuntimeProfile { ToolMode = mode, PtcWorkspace = workspace }
        }, JsonSerializerOptions.Web));
    }

    private static readonly string[] Searches = ["list_dir", "file_read", "search_grep", "file_search"];
    private RuntimeDispatchRequest SearchRequest => Request with
    {
        CapabilityPolicy = new() { AllowedToolNames = ["run_code", .. Searches] }
    };

    private AgentExecutionService Create(string? mode = "ptc", bool enabled = true, bool denyRoot = false,
        HostToolContributions? mounts = null, string[]? bindings = null, string[]? code = null,
        Func<PtcExecutionOptions, PtcExecutionOptions>? adjust = null, bool instanceAccess = false,
        Action<FirewallContext>? afterCheck = null, bool discovery = false,
        IWorkspaceProjectRootResolver? projectRoots = null)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive();
        WriteManifest(mode, instanceAccess ? new AgentCodeAccess
            { Directories = ["src"], TextSearch = false, FileSearch = false } : null);
        Directory.CreateDirectory(Path.Combine(Root, "src"));
        File.WriteAllText(Path.Combine(Root, "src/A.cs"), "// SecretSample CancellationToken");
        File.WriteAllText(Path.Combine(Root, "src/B.cs"), "// Other");
        Directory.CreateDirectory(Paths.ConfigRoot);
        var options = new PtcExecutionOptions
        {
            AllowedBindings = bindings ?? ["list_dir", "file_read"],
            PreloadBindings = bindings ?? ["list_dir", "file_read"],
            Enabled = enabled, SampleRoot = Root, AllowedAgentIds = [_id], AllowedTemplateIds = ["pilot"],
            SampleSha256 = new[] { "src/A.cs", "src/B.cs" }.ToDictionary(s => s,
                s => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(Root, s)))))
        };
        if (code is not null)
            options = options with { CodeWorkspaceRoot = Root, CodeDirectories = code, SampleRoot = "", SampleSha256 = [] };
        if (adjust is not null) options = adjust(options);
        File.WriteAllText(Paths.SystemConfigFile(RuntimeExecutionConfigService.FileName),
            JsonSerializer.Serialize(new RuntimeExecutionOptions { Ptc = instanceAccess ? null : options }, JsonSerializerOptions.Web));
        var config = new RuntimeExecutionConfigService(Paths, NullLogger<RuntimeExecutionConfigService>.Instance);
        var sessions = new AgentSessionManager(NullLogger<AgentSessionManager>.Instance, Paths);
        var store = new InMemoryRuntimeSessionStore();
        var journal = new ExecutionJournal();
        var control = new ExecutionControlRegistry();
        var memory = Mock.Of<IMemoryEngine>();
        var sandbox = new SandboxExecutor(NullLogger<SandboxExecutor>.Instance);
        var packages = new AgentSkillPackageRegistry();
        var skills = new SkillRuntime([], sandbox, NullLogger<SkillRuntime>.Instance);
        var prompt = new SystemPromptBuilder(memory, skills, packages, NullLogger<SystemPromptBuilder>.Instance,
            new StartupEnvironmentInfo(), dataPaths: Paths);
        var environment = Mock.Of<IExecutionEnvironmentProvider>(e => e.OsDescription == "Windows" &&
            e.OsArchitecture == "X64" && e.RuntimeVersion == "10.0" && e.DefaultShell == "pwsh" &&
            e.AppBaseDirectory == Root && e.PathSeparator == "\\" && e.EnvironmentFingerprint == "test");
        if (projectRoots != null)
            environment = new DefaultExecutionEnvironmentProvider(new StartupEnvironmentInfo(Paths), Paths, projectRoots);
        var pipeline = new ContextPipeline(memory, skills, packages, prompt, new MemoryCache(new MemoryCacheOptions()),
            new ContextAssemblyStore(), NullLogger<ContextPipeline>.Instance, environment, dataPaths: Paths);
        var manager = new ContextWindowManager(sessions, store, control, journal, NullLogger<ContextWindowManager>.Instance);
        var guard = new AgentWorkspaceGuard(new AgentProfileProvider(Paths));
        var discoveryServices = new Mock<IServiceProvider>();
        var registry = mounts is null
            ? new PuddingToolRegistry([.. discovery ? new IPuddingTool[] { new SearchToolsTool(discoveryServices.Object) } : [],
                new FileReadTool(), new ListDirectoryTool(), new FileSearchTool([]),
                new FileWriteTool(Paths, new AuditLogger(Paths), NullLogger<FileWriteTool>.Instance),
                new SearchGrepTool(NullLogger<SearchGrepTool>.Instance, Mock.Of<IFullTextSearchEngine>())])
            : new PuddingToolRegistry([], contextualToolSources: [mounts]);
        discoveryServices.Setup(x => x.GetService(typeof(IPuddingToolRegistry))).Returns(registry);
        var authorization = new InMemoryToolAuthorizationService();
        var runtime = Mock.Of<IRuntimeControlService>(r => r.Mode == RuntimeExecutionMode.Normal);
        var accessLevels = new AgentAccessLevelService(Paths);
        var realFirewall = new AgentFirewall(runtime, new ToolPermissionPolicyService(), registry, authorization, null, sandbox,
            accessLevels: accessLevels);
        var firewall = new Mock<IAgentFirewall>();
        firewall.Setup(f => f.EvaluateAsync(It.IsAny<FirewallContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (FirewallContext context, CancellationToken ct) =>
            {
                _checks.Add(context.ToolId);
                if (context.ToolId == "run_code")
                {
                    Assert.AreEqual("run_code", context.BoundDescriptor?.ToolId);
                    if (denyRoot) return FirewallDecision.Deny("Denied", FirewallGate.Authorization);
                }
                var decision = await realFirewall.EvaluateAsync(context, ct);
                afterCheck?.Invoke(context);
                return decision;
            });
        var executor = new PuddingToolExecutionService(registry, sandbox,
            NullLogger<PuddingToolExecutionService>.Instance, firewall: firewall.Object,
            authorizationService: authorization, accessLevels: accessLevels, runtimeControl: runtime);
        var tools = new ToolInvocationService(executor, guard);
        var vault = new Mock<IKeyVaultService>();
        vault.Setup(v => v.StripAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, CancellationToken _) => value);
        vault.Setup(v => v.InjectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, CancellationToken _) => value);
        return new(sessions, store, memory, sandbox, _model, skills, new AgentExecutionGuardrails(), control, journal,
            new CompletionPolicy(), packages, new SkillPackageDownloadService(Mock.Of<IHttpClientFactory>(),
                NullLogger<SkillPackageDownloadService>.Instance), [], pipeline, manager,
            NullLogger<AgentExecutionService>.Instance, new SessionExecutionGate(NullLogger<SessionExecutionGate>.Instance),
            toolInvocationService: tools, toolSchemaService: new PuddingToolSchemaService(registry),
            keyVaultService: vault.Object, runtimeExecutionConfig: config,
            ptcBridge: new PtcReadOnlyBridge(tools, registry, guard, Paths, projectRoots));
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        if (Directory.Exists(Paths.DataRoot)) Directory.Delete(Paths.DataRoot, recursive: true);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HostExportsArePinnedOnlyForTheirCurrentActivation(bool stream)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IToolPermissionPolicyService>(new ToolPermissionPolicyService());
        HostToolContributions.Register(services);
        services.AddPuddingTool<FileReadTool>();
        services.AddPuddingTool<ListDirectoryTool>();
        await using var provider = services.BuildServiceProvider();
        await using var mounts = new HostToolContributions(provider,
        [
            new HostToolPackage("files", "1", new() { ["file_read"] = typeof(FileReadTool).FullName! }, "read"),
            new HostToolPackage("filesystem", "1", new() { ["list_dir"] = typeof(ListDirectoryTool).FullName! }, "list")
        ]);
        var context = new ToolExecutionContext
        {
            WorkspaceId = _id, AgentInstanceId = _id, SessionId = _id, CapabilityPolicy = Request.CapabilityPolicy
        };
        var scope = ExecutablePluginService.Scope(context);
        var activation = mounts.Load("read", scope, "initial", null, true, context);
        IPuddingTool Read() => mounts.ListTools(context).Single(t => t.Descriptor.ToolId == "file_read");
        var first = Read();
        Assert.AreSame(first, Read());
        Assert.IsEmpty(mounts.ListTools(context with { CapabilityPolicy = new() { AllowedToolNames = ["other"] } }));
        var result = await Execute(Create(mounts: mounts), stream);
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir", "file_read", "file_read" }, _checks, result);
        StringAssert.Contains(result, "verified");
        await mounts.UnloadAsync(activation.ActivationId, scope, null, CancellationToken.None);
        Assert.IsFalse(mounts.ListTools(context).Any(t => t.Descriptor.ToolId == "file_read"));
        mounts.Load("read", scope, "reload", null, true, context);
        Assert.AreNotSame(first, Read());
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task SearchesUseOnlyAuthorizedHandlesAndReturnRelativePaths(bool stream)
    {
        var loop = Create(bindings: Searches);
        _model.OnFirst = () => File.WriteAllText(Path.Combine(Root, "src/Late.cs"), "CancellationToken");
        _model.Calls = [Call("""
            const names = await tools.file_search({directory:"src",pattern:"*.cs",max_results:8})
            const hits = await tools.search_grep({directory:"src",query:"CancellationToken",max_results:8})
            const page = await tools.file_read({path:hits.matches[0].path,head_lines:1})
            inspect({names, hits: hits.matches.map(x => [x.path,x.line]), ok: page.text.includes("CancellationToken")})
            """)];
        string result = await Execute(loop, stream, SearchRequest);
        Assert.HasCount(2, _model.Requests, File.ReadAllText(Audit));
        var sdk = _model.Requests[0].Tools.Single().Description;
        StringAssert.Contains(sdk, "search_grep");
        StringAssert.Contains(sdk, "file_search");
        CollectionAssert.AreEqual(new[] { "run_code", "file_search", "search_grep", "file_read" }, _checks, result);
        var summary = _model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content;
        StringAssert.Contains(summary, "\"paths\":[\"src/A.cs\",\"src/B.cs\"]");
        StringAssert.Contains(summary, "\"hits\":[[\"src/A.cs\",1]]");
        StringAssert.Contains(summary, "\"ok\":true");
        Assert.DoesNotContain("Late.cs", summary);
        Assert.DoesNotContain("SecretSample", summary);
        StringAssert.Contains(File.ReadAllText(Audit), "\"used\":4");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task CodeWorkspaceUsesOneFrozenViewForAllFourTools(bool stream)
    {
        var loop = Create(bindings: Searches, code: ["Source/Lib"]);
        var path = Path.Combine(Root, "Source/Lib/Nested");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "User.ts"), "class User {\n  load() {}\n}");
        File.WriteAllText(Path.Combine(path, "Old.cs"), "class Old {}");
        File.WriteAllText(Path.Combine(path, "Skip.cs"), "const string password = \"blocked\";");
        File.WriteAllText(Path.Combine(Root, "Source/Other.cs"), "class Other {}");
        _model.OnFirst = () =>
        {
            File.WriteAllText(Path.Combine(path, "User.ts"), "class Replaced {}");
            File.Delete(Path.Combine(path, "Old.cs"));
            File.WriteAllText(Path.Combine(path, "Late.cs"), "class Late {}");
        };
        _model.Calls = [Call("""
            const root = await tools.list_dir({path:".",max_entries:16})
            const files = await tools.file_search({directory:".",pattern:"*",max_results:16})
            const hits = await tools.search_grep({directory:"Source/Lib",query:"class ",max_results:16})
            const pages = await Promise.all(hits.matches.map(async m =>
                (await tools.file_read({path:m.path,offset_lines:m.line-1,limit_lines:1})).text))
            inspect({root:root.entries.map(x => x.path), files:files.paths, pages})
            """)];
        string result = await Execute(loop, stream, SearchRequest);
        Assert.HasCount(2, _model.Requests, result + File.ReadAllText(Audit));
        StringAssert.Contains(_model.Requests[0].Tools.Single().Description!, "source snapshot");
        var response = _model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content;
        StringAssert.Contains(response, "\"root\":[\"Source\"]");
        StringAssert.Contains(response, "\"files\":[\"Source/Lib/Nested/Old.cs\",\"Source/Lib/Nested/User.ts\"]");
        StringAssert.Contains(response, "\"pages\":[\"class Old {}\",\"class User {\"]");
        Assert.DoesNotContain(Root, response);
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir", "file_search", "search_grep", "file_read", "file_read" }, _checks);
    }

    [TestMethod]
    public async Task SourceTreeRespectsWorkspaceDenyBeforeSearch()
    {
        var loop = Create(bindings: Searches, code: ["src"]);
        await File.WriteAllTextAsync(Path.Combine(Paths.AgentInstanceRoot(_id), "permissions.json"),
            """{"filesystem":{"deny":["workspace/src/A.cs"]}}""");
        _model.Calls = [Call("""
            const a = await tools.file_search({directory:"src",pattern:"*",max_results:4})
            const b = await tools.search_grep({directory:"src",query:"CancellationToken",max_results:4})
            inspect([a.paths,b.matches.length])
            """)];
        var result = await Execute(loop, true, SearchRequest);
        Assert.HasCount(2, _model.Requests, result);
        StringAssert.Contains(_model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content,
            "[[\"src/B.cs\"],0]");
    }

    [TestMethod]
    [DataRow("../src/A.cs")]
    [DataRow("src/a.cs")]
    [DataRow("src/A.cs:secret")]
    [DataRow("src/Unlisted.cs")]
    [DataRow("src/Hidden.dat")]
    [DataRow("src/.git/key.cs")]
    [DataRow("Other/Allow.cs")]
    public async Task CodeReadNeverReopensUnapprovedPaths(string path)
    {
        var loop = Create(bindings: Searches, code: ["src"]);
        File.WriteAllText(Path.Combine(Root, "src/Hidden.dat"), "hidden");
        _model.OnFirst = () => File.WriteAllText(Path.Combine(Root, "src/Unlisted.cs"), "too late");
        _model.Calls = [Call("inspect(await tools.file_read({path:" + JsonSerializer.Serialize(path) + ",head_lines:1}))")];
        Assert.IsFalse((await loop.ExecuteAsync(SearchRequest)).IsSuccess);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks);
        StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod, DataRow("root"), DataRow("mixed"), DataRow("dirs"), DataRow("escape")]
    public async Task InvalidCodePolicyNeverAsksModel(string option)
    {
        var loop = Create(bindings: Searches, code: ["src"], adjust: opts => option switch
        {
            "root" => opts with { CodeWorkspaceRoot = Paths.WorkspacesRoot },
            "mixed" => opts with { SampleRoot = Root },
            "dirs" => opts with { CodeDirectories = [] },
            _ => opts with { CodeDirectories = ["../src"] }
        });
        Assert.IsFalse((await loop.ExecuteAsync(SearchRequest)).IsSuccess);
        Assert.IsEmpty(_model.Requests);
        Assert.IsEmpty(_checks);
    }

    [TestMethod]
    public async Task GrepOnlySdkLimitsResultsAndTreatsRegexAsLiteral()
    {
        var loop = Create(bindings: ["file_read", "search_grep", "list_dir"]);
        _model.Calls = [Call("""
            const a = await tools.search_grep({directory:"src",query:"//",max_results:1})
            const b = await tools.search_grep({directory:"src",query:".*",max_results:1})
            inspect([a.matches.length, a.truncated, b.matches.length, b.truncated])
            """)];
        var result = await Execute(loop, true, SearchRequest);
        Assert.HasCount(2, _model.Requests, File.ReadAllText(Audit));
        Assert.DoesNotContain("file_search", _model.Requests[0].Tools.Single().Description!);
        StringAssert.Contains(_model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content,
            "[1,true,0,false]");
    }

    [TestMethod, DataRow("file_search"), DataRow("search_grep")]
    public async Task OneDeniedFileStopsSearchBeforeDispatch(string toolName)
    {
        var loop = Create(bindings: Searches);
        await File.WriteAllTextAsync(Path.Combine(Paths.AgentInstanceRoot(_id), "permissions.json"),
            """{"filesystem":{"deny":["workspace/src/A.cs"]}}""");
        _model.Calls = [Call(toolName == "file_search"
            ? """inspect(await tools.file_search({directory:"src",pattern:"*",max_results:8}))"""
            : """inspect(await tools.search_grep({directory:"src",query:"Other",max_results:8}))""")];
        Assert.IsFalse((await loop.ExecuteAsync(SearchRequest)).IsSuccess);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks);
        StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod]
    public async Task ConfiguredSearchWithoutAgentGrantNeverReachesModel()
    {
        var loop = Create(bindings: Searches);
        Assert.IsFalse((await loop.ExecuteAsync(Request)).IsSuccess);
        Assert.IsEmpty(_model.Requests);
        Assert.IsNull(PtcReadCatalog.Select(Searches, ["list_dir", "file_read"]));
        Assert.IsNull(PtcReadCatalog.Select(["list_dir", "file_read", "file_read"], Searches));
        Assert.IsNull(PtcReadCatalog.Select(["list_dir", "file_read", "shell"], ["list_dir", "file_read", "shell"]));
    }

    [TestMethod]
    [DataRow("search_grep", """{directory:"../",query:"x",max_results:1}""")]
    [DataRow("search_grep", """{directory:"src",query:".",backend:"index",max_results:1}""")]
    [DataRow("search_grep", """{directory:"src",query:"x".repeat(129),max_results:1}""")]
    [DataRow("file_search", """{directory:"src",pattern:"../*",max_results:1}""")]
    [DataRow("file_search", """{directory:"src",pattern:"*",max_results:65}""")]
    public async Task UntrustedSearchScopeOrUnboundedArgumentsStopBeforeDispatch(string tool, string args)
    {
        var loop = Create(bindings: Searches);
        _model.Calls = [Call($"inspect(await tools.{tool}({args}))")];
        Assert.IsFalse((await loop.ExecuteAsync(SearchRequest)).IsSuccess);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks);
        Assert.HasCount(1, _model.Requests);
    }

    [TestMethod]
    public async Task FilenameSearchDoesNotExposeGrepOrUnrequestedFiles()
    {
        var loop = Create(bindings: ["file_search", "list_dir", "file_read"]);
        _model.Calls = [Call("""
            const a = await tools.file_search({directory:"src",pattern:"A?.cs",max_results:3})
            const b = await tools.file_search({directory:"src",pattern:"*.cs",max_results:1})
            inspect([a.paths.length, b.paths, b.truncated])
            """)];
        var result = await Execute(loop, false, SearchRequest);
        Assert.HasCount(2, _model.Requests, result);
        Assert.DoesNotContain("search_grep", _model.Requests[0].Tools.Single().Description!);
        StringAssert.Contains(_model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content,
            "[0,[\"src/A.cs\"],true]");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task CompleteInspectAllowsConciseAnswerWithoutRetry(bool stream)
    {
        _model.Answer = "FILES=1";
        var result = await Execute(Create(), stream, Request with { MaxRounds = 6 });
        Assert.HasCount(2, _model.Requests, result);
        StringAssert.Contains(result, "FILES=1");
        StringAssert.Contains(File.ReadAllText(Audit), "\"workerReadyMs\":");
    }

    [TestMethod, DataRow(""), DataRow("    "), DataRow("no-inspect")]
    public async Task MissingAnswerOrInspectRetainsShortReplyGuard(string mode)
    {
        _model.Answer = mode == "no-inspect" ? "ok" : mode;
        if (mode == "no-inspect") _model.Calls = [Call("const x = 1")];
        var result = await Execute(Create(), true, Request with { MaxRounds = 6 });
        Assert.HasCount(4, _model.Requests, result);
        Assert.HasCount(1, _checks.Where(x => x == "run_code").ToArray());
    }

    [TestMethod, DataRow(false, "openai"), DataRow(true, "openai"),
        DataRow(false, "responses"), DataRow(true, "responses")]
    public async Task OneRootTwoReadsAndOnlySummaryEntersHistory(bool stream, string protocol)
    {
        var loop = Create();
        var request = Request;
        var result = await Execute(loop, stream, request with
        {
            LlmConfig = request.LlmConfig! with { Protocol = protocol },
            CallerLlmSnapshot = new("deepseek", "deepseek-chat", protocol, [])
        });
        Assert.HasCount(2, _model.Requests, result);
        foreach (var sent in _model.Requests)
        {
            Assert.AreEqual("run_code", sent.Tools.Single().Name);
            StringAssert.Contains(sent.Tools.Single().Description, "file_read");
        }
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir", "file_read", "file_read" }, _checks, result);
        var history = _model.Requests[1].Messages;
        Assert.AreEqual("parent", history.Single(m => m.Role == ChatRole.Assistant).ToolCalls!.Single().Id);
        var summary = history.Single(m => m.Role == ChatRole.Tool);
        Assert.AreEqual("parent", summary.ToolCallId);
        StringAssert.Contains(summary.Content, "A.cs");
        var audit = File.ReadAllText(Audit);
        StringAssert.Contains(audit, "\"used\":4");
        var exposed = JsonSerializer.Serialize(history) + result + audit;
        foreach (var forbidden in new[] { "PRIVATE_CODE", "PRIVATE_PURPOSE", "SecretSample", "B.cs" })
            Assert.DoesNotContain(forbidden, exposed);
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ExactBudgetPermitsOnlyFinalAnswer(bool stream)
    {
        var loop = Create();
        var result = await Execute(loop, stream, Request with { MaxToolCallsTotal = 4 });
        Assert.HasCount(2, _model.Requests, result);
        Assert.IsEmpty(_model.Requests[1].Tools);
        StringAssert.Contains(result, "verified");
        StringAssert.Contains(File.ReadAllText(Audit), "\"used\":4");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task SharedBudgetStopsExcessChildAndDoesNotRetry(bool stream)
    {
        var loop = Create();
        var result = await Execute(loop, stream, Request with { MaxToolCallsTotal = 2 });
        Assert.HasCount(1, _model.Requests, result);
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir" }, _checks);
        var audit = File.ReadAllText(Audit);
        StringAssert.Contains(audit, "\"used\":2");
        StringAssert.Contains(audit, "BudgetExceeded");
    }

    [TestMethod]
    public async Task PersistedModeAndRunIdentityCannotBeReplayedOrChangedInSession()
    {
        var loop = Create();
        var request = Request;
        var result = await loop.ExecuteAsync(request);
        Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
        Assert.IsFalse((await loop.ExecuteAsync(request)).IsSuccess);
        WriteManifest("native");
        Assert.IsFalse((await loop.ExecuteAsync(request with
            { ExecutionIdentity = request.ExecutionIdentity! with { RunId = "other" } })).IsSuccess);
        Assert.HasCount(2, _model.Requests);
    }

    [TestMethod]
    public async Task BufferedLegacyToolEnvelopeNeverDispatches()
    {
        var loop = Create();
        _model.FirstText = """{"status":"CONTINUE","message":"go","tool":{"name":"file_read","args":{"path":"src/A.cs"}}}""";
        var result = await loop.ExecuteAsync(Request);
        Assert.IsFalse(result.IsSuccess);
        Assert.IsEmpty(_checks);
        Assert.HasCount(1, _model.Requests);
    }

    [TestMethod]
    public async Task OnlyOneExactEntryAndStrictArgumentsAreAdmitted()
    {
        var loop = Create();
        _model.Calls = [new("root", "run_code", """{"description":"read","code":"inspect(1)","code":"inspect(2)"}""")];
        var result = await loop.ExecuteAsync(Request);
        Assert.IsFalse(result.IsSuccess);
        Assert.IsEmpty(_checks);
        Assert.HasCount(1, _model.Requests);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public async Task HybridSwitchesAcrossRoundsUnderOneBudget(bool stream, bool programFirst)
    {
        var loop = Create("hybrid", instanceAccess: true);
        ToolCall native = new("native", "list_dir", """{"path":"src","max_entries":4}""");
        var program = Call("""
            // PRIVATE_CODE
            const data = await tools.call({name:"file_read",args:{path:"src/A.cs",head_lines:1}})
            inspect(data.includes("CancellationToken"))
            """);
        _model.Calls = [programFirst ? program : native];
        _model.SecondCalls = [programFirst ? native : program];
        string result = await Execute(loop, stream, Request with { MaxRounds = 5, MaxToolCallsTotal = 3 });
        CollectionAssert.AreEqual(programFirst ? new[] { "run_code", "file_read", "list_dir" }
            : new[] { "list_dir", "run_code", "file_read" }, _checks, result);
        Assert.HasCount(3, _model.Requests);
        Assert.IsTrue(_model.Requests[0].Tools.Any(t => t.Name == "run_code"));
        Assert.IsTrue(_model.Requests[0].Tools.Any(t => t.Name == "list_dir"));
        Assert.IsEmpty(_model.Requests[2].Tools);
        Assert.IsFalse(JsonSerializer.Serialize(_model.Requests[2].Messages).Contains("PRIVATE_CODE"));
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task VerifiedWebHybridCanSearchAndReadTextAtWorkspaceRoot(bool stream)
    {
        var loop = Create("hybrid", instanceAccess: true);
        WriteManifest("hybrid", new() { Directories = ["."] });
        File.WriteAllText(Path.Combine(Root, "Guide.md"), "Workspace overview");
        var request = SearchRequest;
        _model.Calls = [Call("""
            await tools.call({name:"list_dir",args:{path:".",max_entries:4}})
            const page = await tools.call({name:"file_read",args:{path:"Guide.md",head_lines:1}})
            inspect(page)
            """)];
        var result = await Execute(loop, stream, request with
        {
            Origin = null,
            ExecutionIdentity = request.ExecutionIdentity! with { VerifiedWebUserId = request.UserId },
            LlmConfig = request.LlmConfig! with { Protocol = "responses" },
            CallerLlmSnapshot = new("deepseek", "deepseek-chat", "responses", [])
        });
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir", "file_read" }, _checks, result);
        Assert.IsTrue(_model.Requests[0].Tools.Any(t => t.Name == "list_dir"));
        StringAssert.Contains(_model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content,
            "Workspace overview");
    }

    [TestMethod, DataRow(true, "hybrid", true), DataRow(false, "hybrid", true),
     DataRow(true, "native", false), DataRow(true, "hybrid", false)]
    public async Task SearchFindsRunCodeOnlyForAnAdmittedHybridTurn(bool stream, string mode, bool allowed)
    {
        var loop = Create(mode, instanceAccess: true, discovery: true);
        WriteManifest(mode);
        _model.Calls = [new("discover", "search_tools", """{"query":"run_code","max_results":5}""")];
        if (allowed) _model.SecondCalls = [Call("inspect(42)")];
        var result = await Execute(loop, stream, Request with
        {
            Origin = null, MaxRounds = 5,
            ExecutionIdentity = Request.ExecutionIdentity! with { VerifiedWebUserId = Request.UserId },
            LlmConfig = Request.LlmConfig! with { Protocol = "responses" },
            CapabilityPolicy = new() { AllowedToolNames = mode == "native" || allowed
                ? ["run_code", "search_tools"] : ["search_tools"] }
        });
        Assert.IsGreaterThanOrEqualTo(2, _model.Requests.Count, result);
        var response = _model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content!;
        StringAssert.Contains(response, allowed ? "\"loaded_tool_ids\":[\"run_code\"]" : "\"matches\":[]", response);
        Assert.AreEqual(allowed, _model.Requests[1].Tools.Any(t => t.Name == "run_code"));
        if (allowed)
        {
            CollectionAssert.AreEqual(new[] { "search_tools", "run_code" }, _checks, result);
            StringAssert.Contains(_model.Requests[2].Messages.Last(m => m.Role == ChatRole.Tool).Content, "42");
        }
        else Assert.IsFalse(File.Exists(Audit));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ProjectBasePath_InstanceSourceSnapshotUsesBoundProjectAndRejectsOtherCwd(bool stream)
    {
        var project = Path.Combine(Paths.DataRoot, "projects", _id);
        Directory.CreateDirectory(Path.Combine(project, "src", "lib"));
        File.WriteAllText(Path.Combine(project, "src", "lib", "Project.cs"), "class ProjectOnly {}");
        var resolver = Mock.Of<IWorkspaceProjectRootResolver>(r => r.ResolveProjectRoot(_id) == project);
        var loop = Create(instanceAccess: true, projectRoots: resolver);
        WriteManifest("ptc", new() { Directories = ["src/lib"] });
        Directory.CreateDirectory(Path.Combine(Root, "src", "lib"));
        File.WriteAllText(Path.Combine(Root, "src", "lib", "Project.cs"), "class ManagedOnly {}");
        await Execute(loop, stream, SearchRequest);
        Assert.IsEmpty(_model.Requests, "An explicit cwd cannot redirect a project grant to the managed workspace.");
        Assert.IsFalse(File.Exists(Audit));

        _model.Calls = [Call("""inspect((await tools.file_read({path:"src/lib/Project.cs",head_lines:1})).text)""")];
        var result = await Execute(loop, stream, SearchRequest with { WorkingDirectory = null });
        Assert.HasCount(2, _model.Requests, result);
        var response = _model.Requests[1].Messages.Single(m => m.Role == ChatRole.Tool).Content;
        StringAssert.Contains(response, "ProjectOnly");
        Assert.DoesNotContain("ManagedOnly", response);
        Assert.IsTrue(File.Exists(Audit));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task UnreadableWorkspaceSelectionReportsDirectoryWithoutCallingModel(bool stream)
    {
        var loop = Create("ptc", instanceAccess: true);
        WriteManifest("ptc", new() { Directories = ["MissingFolder"] });
        var result = await Execute(loop, stream, SearchRequest);
        if (stream) result = JsonSerializer.Deserialize<JsonElement>(result).GetProperty("message").GetString()!;
        StringAssert.Contains(result, "只读目录");
        Assert.DoesNotContain("DeepSeek", result);
        Assert.DoesNotContain(Root, result);
        Assert.DoesNotContain("MissingFolder", result);
        Assert.IsEmpty(_model.Requests);
        Assert.IsEmpty(_checks);
        Assert.IsFalse(File.Exists(Audit));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridNativeBatchNeedsNoDirectoryOrProgramStartup(bool stream)
    {
        var loop = Create("hybrid", instanceAccess: true);
        WriteManifest("hybrid", new() { Directories = ["MissingFolder"] });
        _model.Calls = [new("a", "list_dir", """{"path":"src"}"""),
            new("b", "file_read", """{"path":"src/A.cs","head_lines":1}""")];
        var result = await Execute(loop, stream, Request);
        CollectionAssert.AreEqual(new[] { "list_dir", "file_read" }, _checks, result);
        Assert.IsFalse(File.Exists(Audit));
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow("auto", false), DataRow("full", true), DataRow("temporary", true)]
    public async Task HybridProgramUsesCurrentStudioAccessLevelForEachOperation(string level, bool written)
    {
        var loop = Create("hybrid", instanceAccess: true);
        WriteManifest("hybrid");
        var access = new AgentAccessLevelService(Paths);
        if (level != "auto")
            access.Set(_id, AgentAccessLevel.Full, level == "temporary" ? AgentAccessLevelService.TemporaryGrantDuration : null);
        _model.Calls = [Call("""
            await tools.call({name:"file_write",args:{path:"output.txt",content:"approved"}})
            inspect("done")
            """)];
        var result = await Execute(loop, true, Request with
        {
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "file_write"], AllowFileWrite = true }
        });
        CollectionAssert.AreEqual(new[] { "run_code", "file_write" }, _checks, result);
        Assert.AreEqual(written, File.Exists(Path.Combine(Root, "output.txt")), result);
        if (written) Assert.AreEqual("approved", File.ReadAllText(Path.Combine(Root, "output.txt")));
        else StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod]
    public async Task HybridRevocationDuringProgramAppliesToNextWrite()
    {
        var access = new AgentAccessLevelService(Paths);
        var loop = Create("hybrid", instanceAccess: true, afterCheck: context =>
        {
            // The first write has already resolved its mode. Revoke before the second one.
            if (context.ToolId == "file_write" && _checks.Count == 2)
                access.Set(_id, AgentAccessLevel.Auto);
        });
        WriteManifest("hybrid");
        access.Set(_id, AgentAccessLevel.Full, AgentAccessLevelService.TemporaryGrantDuration);
        _model.Calls = [Call("""
            await tools.call({name:"file_write",args:{path:"first.txt",content:"approved"}})
            await tools.call({name:"file_write",args:{path:"second.txt",content:"blocked"}})
            """)];
        var result = await Execute(loop, false, Request with
        {
            LlmProfile = Request.LlmProfile! with { ProviderId = "another-api" },
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "file_write"], AllowFileWrite = true }
        });
        CollectionAssert.AreEqual(new[] { "run_code", "file_write", "file_write" }, _checks, result);
        Assert.AreEqual("approved", File.ReadAllText(Path.Combine(Root, "first.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(Root, "second.txt")));
        StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod]
    [DataRow(false, 3, "throw Error('PRIVATE_EXCEPTION')", "Runtime", "程序运行出错")]
    [DataRow(true, 3, "throw Error('PRIVATE_EXCEPTION')", "Runtime", "程序运行出错")]
    [DataRow(false, 1, "inspect({id:undefined})", "UndefinedInspection", "缺失的值")]
    [DataRow(true, 1, "await tools.call({name:'file_write',args:{path:undefined}})", "UndefinedArgument", "未发出该请求")]
    public async Task HybridProgramFailureAfterWriteReportsProgressWithoutReplay(
        bool stream, int rounds, string tail, string fault, string reason)
    {
        var loop = Create("hybrid", instanceAccess: true);
        WriteManifest("hybrid");
        new AgentAccessLevelService(Paths).Set(_id, AgentAccessLevel.Full);
        _model.Calls = [Call($$$"""
            await tools.call({name:"file_write",args:{path:"once.txt",content:"PRIVATE_VALUE"}})
            inspect("PRIVATE_OUTPUT")
            {{{tail}}}
            """)];
        var request = Request with
        {
            MaxRounds = rounds, MaxToolCallsTotal = 2,
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "file_write"], AllowFileWrite = true }
        };
        string message;
        if (stream)
        {
            var frames = new List<ServerSentEventFrame>();
            await foreach (var frame in loop.ExecuteStreamAsync(request)) frames.Add(frame);
            var terminal = frames.Single(f => f.Event == SseEventTypes.Error);
            message = JsonSerializer.Deserialize<JsonElement>(terminal.Data).GetProperty("message").GetString()!;
            var result = JsonSerializer.Deserialize<JsonElement>(frames.Single(f => f.Event == SseEventTypes.ToolResult).Data);
            StringAssert.StartsWith(result.GetProperty("error").GetString()!, message);
            StringAssert.Contains(result.GetProperty("error").GetString()!, $"programFault={fault}");
        }
        else
        {
            var response = await loop.ExecuteAsync(request);
            Assert.IsFalse(response.IsSuccess);
            message = response.ErrorMessage!;
        }
        Assert.AreEqual("PRIVATE_VALUE", File.ReadAllText(Path.Combine(Root, "once.txt")));
        CollectionAssert.AreEqual(new[] { "run_code", "file_write" }, _checks);
        Assert.HasCount(1, _model.Requests);
        var audit = File.ReadAllText(Audit);
        StringAssert.Contains(audit, "\"used\":2");
        StringAssert.Contains(audit, "\"status\":\"Failed\"");
        StringAssert.Contains(audit, $"\"programFault\":\"{fault}\"");
        StringAssert.Contains(audit, "\"attempted\":1,\"started\":1,\"failed\":0");
        StringAssert.Contains(message, reason);
        Assert.DoesNotContain(fault, message);
        StringAssert.Contains(message, "1 次工具调用成功");
        StringAssert.Contains(message, "核对");
        Assert.DoesNotContain("PRIVATE_", message + audit);
        Assert.DoesNotContain("status=", message);
    }

    [TestMethod, DataRow("run_code"), DataRow("file_write")]
    public async Task HybridProgramCannotAcquireInvisibleOrRecursiveTools(string tool)
    {
        var loop = Create("hybrid", instanceAccess: true);
        _model.Calls = [Call($"inspect(await tools.call({{name:'{tool}',args:{{}}}}))")];
        var result = await Execute(loop, true);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks, result);
        StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridChecksAndDispatchesVisibleAliasesByCanonicalName(bool stream)
    {
        _model.Calls = [new("a", "list_directory", """{"path":"src"}"""),
            new("b", "read_file", """{"path":"src/A.cs","head_lines":1}""")];
        var result = await Execute(Create("hybrid"), stream);
        CollectionAssert.AreEqual(new[] { "list_dir", "file_read" }, _checks, result);
        Assert.HasCount(2, _model.Requests);
        var batch = _model.Requests[1].Messages.Single(m => m.ToolCalls?.Count == 2);
        CollectionAssert.AreEqual(new[] { "list_dir", "file_read" }, batch.ToolCalls!.Select(c => c.Name).ToArray());
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridLoadsOnlyRequestedAuthorizedDefinitionsBeforeResubmission(bool stream)
    {
        var loop = Create("hybrid", discovery: true);
        _model.Calls = [new("a", "read_file", """{"path":"PRIVATE_PATH"}"""),
            new("b", "list_dir", """{"path":"PRIVATE_DIR"}""")];
        _model.SecondCalls = [new("a", "file_read", """{"path":"src/A.cs","head_lines":1}""")];
        var result = await Execute(loop, stream, Request with
        {
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "search_tools", .. Searches] },
            MaxToolCallsTotal = 2
        });
        Assert.HasCount(3, _model.Requests, result);
        CollectionAssert.AreEquivalent(new[] { "search_tools", "run_code" },
            _model.Requests[0].Tools.Select(t => t.Name).ToArray());
        var retry = _model.Requests[1];
        CollectionAssert.AreEquivalent(new[] { "search_tools", "run_code", "file_read", "list_dir" },
            retry.Tools.Select(t => t.Name).ToArray());
        StringAssert.Contains(retry.Messages.Last().Content, "file_read");
        StringAssert.Contains(retry.Messages.Last().Content, "not executed");
        Assert.IsFalse(retry.Messages.Any(m => m.ToolCalls is not null || m.Role == ChatRole.Tool));
        CollectionAssert.AreEqual(new[] { "file_read" }, _checks, result);
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(_model.Requests.Select(r => r.Messages)) + result);
        Assert.DoesNotContain("not executed", JsonSerializer.Serialize(_model.Requests[2].Messages));
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridRepeatedUnavailableGetsOneAnswerOnlyRoundWithPriorResults(bool stream)
    {
        _model.Calls = [new("done", "list_dir", """{"path":"src"}""")];
        _model.SecondCalls = [new("bad", "PRIVATE_UNKNOWN", """{"path":"PRIVATE_PATH"}""")];
        _model.ThirdCalls = [new("retry", "file_write", """{"path":"PRIVATE_TARGET"}""")];
        _model.Answer = "Listed files. No writes.";
        var result = await Execute(Create("hybrid", discovery: true), stream, Request with
        {
            MaxRounds = 7, PreloadToolIds = ["list_dir"],
            LlmConfig = Request.LlmConfig! with { Protocol = "responses" },
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "search_tools", "list_dir"] }
        });
        Assert.HasCount(4, _model.Requests, result);
        StringAssert.Contains(_model.Requests[2].Messages.Last().Content, "search_tools");
        var final = _model.Requests[3];
        Assert.IsEmpty(final.Tools);
        Assert.HasCount(1, final.Messages.Where(m => m.Role == ChatRole.Tool));
        StringAssert.Contains(final.Messages.Last().Content, "not executed");
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(_model.Requests.Select(r => r.Messages)) + result);
        CollectionAssert.AreEqual(new[] { "list_dir" }, _checks, result);
        StringAssert.Contains(result, _model.Answer);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridUnknownMemberPreventsPartialLoadAndDiscoveryCanStillRecover(bool stream)
    {
        var loop = Create("hybrid", discovery: true);
        _model.Calls = [new("a", "file_read", "{}"), new("b", "file_write", """{"path":"PRIVATE_TARGET"}""")];
        _model.SecondCalls = [new("search", "search_tools", """{"query":"file_read"}""")];
        _model.ThirdCalls = [new("a", "file_read", """{"path":"src/B.cs","head_lines":1}""")];
        var result = await Execute(loop, stream, Request with
        {
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "search_tools", "file_read"] },
            MaxRounds = 4
        });
        Assert.HasCount(4, _model.Requests, result);
        Assert.IsFalse(_model.Requests[1].Tools.Any(t => t.Name == "file_read"));
        Assert.IsTrue(_model.Requests[2].Tools.Any(t => t.Name == "file_read"));
        Assert.IsFalse(_model.Requests.Any(r => r.Tools.Any(t => t.Name == "file_write")));
        CollectionAssert.AreEqual(new[] { "search_tools", "file_read" }, _checks, result);
        Assert.DoesNotContain("PRIVATE_TARGET", JsonSerializer.Serialize(_model.Requests.Select(r => r.Messages)) + result);
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridDeferredToolStillRequiresFreshPermissionCheck(bool stream)
    {
        _model.Calls = [new("a", "file_write", """{"path":"PRIVATE_TARGET"}""")];
        _model.SecondCalls = [new("b", "file_write", """{"path":"blocked.txt","content":"not allowed"}""")];
        var result = await Execute(Create("hybrid", discovery: true), stream, Request with
        {
            CapabilityPolicy = new() { AllowedToolNames = ["run_code", "search_tools", "file_write"], AllowFileWrite = true }
        });
        Assert.HasCount(3, _model.Requests, result);
        Assert.IsTrue(_model.Requests[1].Tools.Any(t => t.Name == "file_write"));
        CollectionAssert.AreEqual(new[] { "file_write" }, _checks, result);
        Assert.IsFalse(File.Exists(Path.Combine(Root, "blocked.txt")));
        Assert.DoesNotContain("PRIVATE_TARGET", JsonSerializer.Serialize(_model.Requests.Select(r => r.Messages)) + result);
        Assert.HasCount(1, _model.Requests[2].Messages.Where(m => m.Role == ChatRole.Tool));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridAnswerOnlyCannotDispatchEvenWhenProviderIgnoresEmptyMenu(bool stream)
    {
        _model.Calls = _model.SecondCalls = [new("bad", "file_write", "{}")];
        _model.ThirdCalls = [new("a", "list_dir", """{"path":"src"}""")];
        var result = await Execute(Create("hybrid"), stream, Request with { MaxRounds = 6 });
        Assert.HasCount(3, _model.Requests, result);
        Assert.IsEmpty(_model.Requests.Last().Tools);
        Assert.IsEmpty(_checks);
        Assert.DoesNotContain("verified", result);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridKeepsPriorSearchResultsWhenThirdRoundToolIsUnavailable(bool stream)
    {
        _model.Calls = [new("a", "search_grep", """{"directory":"src","query":"CancellationToken"}""")];
        _model.SecondCalls = [new("b", "search_grep", """{"directory":"src","query":"Other"}""")];
        _model.ThirdCalls = [new("bad", "PRIVATE_UNKNOWN", """{"path":"PRIVATE_PATH"}""")];
        var result = await Execute(Create("hybrid"), stream, SearchRequest with
        {
            MaxRounds = 4,
            LlmConfig = Request.LlmConfig! with { Protocol = "responses" }
        });
        CollectionAssert.AreEqual(new[] { "search_grep", "search_grep" }, _checks, result);
        Assert.HasCount(4, _model.Requests, result);
        var correction = _model.Requests[3].Messages;
        Assert.HasCount(2, correction.Where(m => m.Role == ChatRole.Tool));
        StringAssert.Contains(correction.Last().Content, "not executed");
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(correction) + result);
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridRejectsWholeBatchThenAdmitsOnlyCorrectedCallWithinBudget(bool stream)
    {
        ToolCall read = new("a", "file_read", """{"path":"src/A.cs","head_lines":1}""");
        _model.Calls = [read, new("b", "write_file", """{"path":"PRIVATE_PATH"}""")];
        _model.SecondCalls = [read];
        var result = await Execute(Create("hybrid"), stream, Request with { MaxToolCallsTotal = 2 });
        CollectionAssert.AreEqual(new[] { "file_read" }, _checks, result);
        Assert.HasCount(3, _model.Requests, result);
        Assert.IsFalse(_model.Requests[1].Messages.Any(m => m.ToolCalls is not null || m.Role == ChatRole.Tool));
        Assert.DoesNotContain("PRIVATE_PATH", JsonSerializer.Serialize(_model.Requests) + result);
        Assert.DoesNotContain("not executed", JsonSerializer.Serialize(_model.Requests[2].Messages));
        Assert.IsFalse(_model.Requests[2].Tools.Any(t => t.Name == "file_write"));
        Assert.IsNotEmpty(_model.Requests[2].Tools);
        StringAssert.Contains(result, "verified");
    }

    [TestMethod, DataRow(false, 1), DataRow(true, 1), DataRow(false, 5), DataRow(true, 5)]
    public async Task HybridCorrectionIsBoundedByOneAttemptAndRoundLimit(bool stream, int maxRounds)
    {
        _model.Calls = [new("unknown", "file_write", "{}")];
        _model.SecondCalls = [new("bad", "run_code", """{"code":"PRIVATE_CODE"}""")];
        var result = await Execute(Create("hybrid"), stream, Request with { MaxRounds = maxRounds });
        Assert.IsEmpty(_checks);
        Assert.HasCount(Math.Min(maxRounds, 2), _model.Requests);
        Assert.DoesNotContain("verified", result);
        Assert.DoesNotContain("PRIVATE_CODE", result);
        if (!stream) StringAssert.Contains(result, maxRounds == 1 ? "不可用的工具" : "程序格式有误");
        Assert.IsFalse(File.Exists(Audit));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridChargesRejectedResponseBeforeDecidingWhetherToCorrect(bool stream)
    {
        _model.Calls = [new("bad", "file_write", "{}")];
        _model.FirstUsage = new() { PromptTokens = 100, CompletionTokens = 10 };
        var result = await Execute(Create("hybrid"), stream, Request with
        {
            UsageBudget = new() { MaxOutputTokens = 10 }
        });
        StringAssert.Contains(result, "budget exhausted");
        Assert.HasCount(1, _model.Requests);
        Assert.IsEmpty(_checks);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task HybridCorrectionNeverReusesAnExecutedCallId(bool stream)
    {
        _model.Calls = [new("same", "list_dir", """{"path":"src"}""")];
        _model.SecondCalls = _model.ThirdCalls = _model.Calls;
        var result = await Execute(Create("hybrid"), stream, Request with { MaxRounds = 5 });
        Assert.HasCount(3, _model.Requests, result);
        CollectionAssert.AreEqual(new[] { "list_dir" }, _checks);
        Assert.DoesNotContain("verified", result);
    }

    [TestMethod, DataRow(false, "ptc"), DataRow(true, "ptc"), DataRow(false, "hybrid"), DataRow(true, "hybrid")]
    public async Task RejectMixedBatchBeforeAnyDispatch(bool stream, string mode)
    {
        var loop = Create(mode);
        _model.Calls = [Call(), new("other", "file_read", "{}")];
        var result = await Execute(loop, stream);
        Assert.IsEmpty(_checks);
        Assert.HasCount(mode == "hybrid" ? 2 : 1, _model.Requests, result);
        StringAssert.Contains(result, mode == "hybrid" ? "verified" : "run_code");
        if (mode == "hybrid")
            Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(_model.Requests[1].Messages) + result);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RejectSampleDriftBeforeProvider(bool stream)
    {
        var loop = Create();
        File.AppendAllText(Path.Combine(Root, "src/A.cs"), "changed");
        await Execute(loop, stream);
        Assert.IsEmpty(_model.Requests);
        Assert.IsEmpty(_checks);
    }

    [TestMethod]
    public async Task DisabledDeploymentAndGuestNeverFallBackToNative()
    {
        var denied = await Create(enabled: false).ExecuteAsync(Request);
        Assert.IsFalse(denied.IsSuccess);
        var guest = await Create().ExecuteAsync(Request with { Origin = Request.Origin! with { IsUnboundChannelSender = true } });
        Assert.IsFalse(guest.IsSuccess);
        Assert.IsEmpty(_model.Requests);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RootFirewallDenialPreventsAllChildren(bool stream)
    {
        var result = await Execute(Create(denyRoot: true), stream);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks, result);
        Assert.HasCount(1, _model.Requests);
        Assert.DoesNotContain("\"program\"", File.ReadAllText(Audit));
    }

    [TestMethod]
    public async Task OnlyMatchingVerifiedWebUserCanRunWithoutChannelOrigin()
    {
        var loop = Create();
        var request = Request with { Origin = null };
        var identity = request.ExecutionIdentity! with { VerifiedWebUserId = request.UserId };
        var verified = request with { ExecutionIdentity = identity };
        Assert.IsFalse((await loop.ExecuteAsync(request)).IsSuccess);
        Assert.IsFalse((await loop.ExecuteAsync(verified with { UserId = "other" })).IsSuccess);
        Assert.IsFalse((await loop.ExecuteAsync(verified with { SessionId = "other" })).IsSuccess);
        Assert.IsFalse((await loop.ExecuteAsync(verified with
            { Origin = Request.Origin! with { IsUnboundChannelSender = true } })).IsSuccess);
        Assert.IsEmpty(_model.Requests);
        Assert.IsNull(JsonSerializer.Deserialize<RuntimeExecutionIdentity>(
            JsonSerializer.Serialize(identity))!.VerifiedWebUserId);
        StringAssert.Contains(await Execute(loop, true, verified), "verified");
        CollectionAssert.AreEqual(new[] { "run_code", "list_dir", "file_read", "file_read" }, _checks);
    }

    [TestMethod]
    public async Task WorkspaceFileRuleAppliesToThePinnedAbsolutePath()
    {
        var loop = Create();
        await File.WriteAllTextAsync(Path.Combine(Paths.AgentInstanceRoot(_id), "permissions.json"),
            """{"filesystem":{"deny":["workspace/src/A.cs"]}}""");
        _model.Calls = [Call("""inspect(await tools.file_read({path:"src/A.cs",head_lines:1}))""")];
        Assert.IsFalse((await loop.ExecuteAsync(Request)).IsSuccess);
        CollectionAssert.AreEqual(new[] { "run_code" }, _checks);
        StringAssert.Contains(File.ReadAllText(Audit), "Denied");
    }

    [TestMethod]
    public async Task WorkspaceDenialPreventsRootExposure()
    {
        var loop = Create();
        await File.WriteAllTextAsync(Path.Combine(Paths.AgentInstanceRoot(_id), "permissions.json"),
            """{"tools":{"deny":["run_code"]}}""");
        Assert.IsFalse((await loop.ExecuteAsync(Request)).IsSuccess);
        Assert.IsEmpty(_model.Requests);
        Assert.IsEmpty(_checks);
    }

    [TestMethod]
    public async Task WrongRouteDelegationAndUnknownModeAreRejectedBeforeModel()
    {
        var loop = Create();
        var wrong = Request with { CallerLlmSnapshot = new("other", "deepseek-chat", "openai", []) };
        Assert.IsFalse((await loop.ExecuteAsync(wrong)).IsSuccess);
        var unsupported = Request with { LlmConfig = Request.LlmConfig! with { Protocol = "unknown" } };
        Assert.IsFalse((await loop.ExecuteAsync(unsupported)).IsSuccess);
        var mismatch = Request with { CallerLlmSnapshot = new("deepseek", "deepseek-chat", "responses", []) };
        Assert.IsFalse((await loop.ExecuteAsync(mismatch)).IsSuccess);
        Assert.IsFalse((await loop.ExecuteAsync(Request with { DelegationDepth = 1 })).IsSuccess);
        WriteManifest("PTC-misspelling");
        Assert.IsFalse((await loop.ExecuteAsync(Request)).IsSuccess);
        Assert.IsEmpty(_model.Requests);
        Assert.IsEmpty(_checks);
    }

    [TestMethod]
    public async Task NativeRemainsDefault()
    {
        _model.Calls = [];
        var result = await Create(mode: null).ExecuteAsync(Request);
        Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
        Assert.IsFalse(_model.Requests.Single().Tools.Any(t => t.Name == "run_code"));
        Assert.IsFalse(File.Exists(Audit));
    }

    private async Task<string> Execute(AgentExecutionService loop, bool stream, RuntimeDispatchRequest? request = null)
    {
        request ??= Request;
        if (!stream)
        {
            var response = await loop.ExecuteAsync(request);
            return response.ErrorMessage ?? response.ReplyText ?? "";
        }
        var frames = new List<string>();
        await foreach (var frame in loop.ExecuteStreamAsync(request)) frames.Add(frame.Data);
        return string.Join("\n", frames);
    }

    private sealed class ScriptedClient : IRuntimeLlmClient
    {
        public List<(ChatMessage[] Messages, LlmToolDefinition[] Tools)> Requests { get; } = [];
        public ToolCall[] Calls { get; set; } = [Call()];
        public ToolCall[] SecondCalls { get; set; } = [];
        public ToolCall[] ThirdCalls { get; set; } = [];
        public TokenUsageDto? FirstUsage { get; set; }
        public string? FirstText { get; set; }
        public Action? OnFirst { get; set; }
        public string Answer { get; set; } = "verified the sample and found one matching file in the provided source.";

        private LlmResponse Next(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, bool stream)
        {
            Requests.Add((messages.ToArray(), tools?.ToArray() ?? []));
            if (Requests.Count == 1) OnFirst?.Invoke();
            if (Requests.Count == 1 && FirstText is not null) return new(FirstText, null);
            if (Requests.Count == 1 && Calls.Length > 0) return new(null, Calls, Usage: FirstUsage) { FinishReason = "tool_calls" };
            if (Requests.Count == 2 && SecondCalls.Length > 0) return new(null, SecondCalls) { FinishReason = "tool_calls" };
            if (Requests.Count == 3 && ThirdCalls.Length > 0) return new(null, ThirdCalls) { FinishReason = "tool_calls" };
            return new(stream ? Answer : JsonSerializer.Serialize(new { status = "DONE", message = Answer }), null);
        }

        public Task<LlmResponse> ChatAsync(string workspaceId, string sessionId, string agentTemplateId,
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null, CancellationToken ct = default) => Task.FromResult(Next(messages, tools, false));

        public async IAsyncEnumerable<StreamDelta> ChatStreamAsync(string workspaceId, string sessionId, string agentTemplateId,
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var response = Next(messages, tools, true);
            int i = 0;
            foreach (var call in response.ToolCalls ?? [])
            {
                yield return new() { ToolCallIndex = i, ToolCallId = call.Id, ToolCallNameDelta = call.Name,
                    ToolCallArgsDelta = call.ArgumentsJson[..1] };
                yield return new() { ToolCallIndex = i++, ToolCallArgsDelta = call.ArgumentsJson[1..] };
            }
            yield return new() { ContentDelta = response.Content, FinishReason = response.FinishReason ?? "stop", Usage = response.Usage };
            await Task.CompletedTask;
        }
    }
}
