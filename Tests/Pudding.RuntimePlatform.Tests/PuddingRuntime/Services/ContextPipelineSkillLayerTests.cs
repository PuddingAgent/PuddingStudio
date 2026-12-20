using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Services;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ContextPipelineSkillLayerTests
{
    [TestMethod]
    public void LongExamplesCanShrinkButConditionsAndFencesStayIntact()
    {
        var example = "示例细节" + new string('a', 250);
        var rule = $"项目规则。{example}。必须验证产物。常规示范。";
        var condition = $"如果仅获预览权限。{example}。禁止提交。例外需授权。";
        var agents = $"# 常规\n{rule}\n{condition}\n~~~\n{rule}\n~~~";
        var brief = MainAgentContext.Project(agents, "AGENTS", 200, true);
        Assert.IsTrue(brief.Length < agents.Length);
        StringAssert.Contains(brief, "项目规则。…必须验证产物。");
        StringAssert.Contains(brief, condition);
        StringAssert.Contains(brief.ReplaceLineEndings("\n"), $"~~~\n{rule}\n~~~");
        Assert.AreEqual(agents, MainAgentContext.Project(agents, "AGENTS", 200, false));
    }

    [TestMethod]
    public void SpecialistProceduresMoveToMatchingTurnWithoutDeferringBoundaries()
    {
        var agents = "# 原则\n必须遵循本地约定\n## Git 构建部署\n必须先执行构建脚本 ABC。\n未经授权不得发布。\n如果有变更必须先检查日志。\n"
            + "## 子代理委派\n必须记录委派编号 DEF。\n禁止披露密钥。\n" + new string('x', 700);
        var brief = MainAgentContext.Project(agents, "AGENTS", 360, true);
        foreach (var item in new[] { "必须遵循本地约定", "未经授权不得发布", "如果有变更必须先检查日志", "禁止披露密钥", "action=guidance" })
            StringAssert.Contains(brief, item);
        Assert.IsFalse(brief.Contains("ABC") || brief.Contains("DEF"));
        Assert.AreEqual(agents, MainAgentContext.Project(agents, "AGENTS", 360, false));
        var build = MainAgentContext.ProcedureHints(agents, "请编译代码");
        StringAssert.Contains(build, "ABC");
        Assert.IsFalse(build.Contains("DEF") || build.Contains("未经授权不得发布"));
        StringAssert.Contains(MainAgentContext.ProcedureHints(agents, "委派"), "DEF");
        Assert.AreEqual("", MainAgentContext.ProcedureHints(agents, "你好"));
        Assert.IsTrue(MainAgentContext.ProcedureHints(agents, "开发和委派").Length < 1300);
    }

    [TestMethod]
    public void RecallKeepsWholeSourceRecordsAndRemovesAlreadyVisibleFacts()
    {
        const string known = "already known fact with reference 2026-12-13";
        const string recent = "also remembered in the recent user history";
        var content = $"--- LAYER: L6-CONTEXT-AUGMENT ---\n[SYSTEM] header\n- [A] {known}\n- [B] {recent}\n- [C] new\ncontinued\n- [D] new\ncontinued\n[SYSTEM] end";
        var result = MainAgentContext.FilterRecall(content, known,
            [new ChatMessage(ChatRole.User, "L6-CONTEXT-AUGMENT " + recent)], 1500);
        Assert.IsFalse(result.Contains(known) || result.Contains(recent) || result.Contains("[D]"));
        StringAssert.Contains(result, "[C] new\ncontinued\n[SYSTEM] end");
        Assert.AreEqual("", MainAgentContext.FilterRecall(content, "", [], 1));
        var roster = MainAgentContext.Roster("A address=valid\n" + new string('长', 3000), 80);
        StringAssert.Contains(roster, "address=valid");
        StringAssert.Contains(roster, "智能体名册");
        Assert.IsFalse(roster.Contains('长'));
    }

    [TestMethod]
    public async Task MainBoot_LazyProtocolsAndBudgetStayOutsideStablePrefix()
    {
        using var temp = new TempDataRoot();
        var files = new AgentSkillFileService(temp.Paths);
        Directory.CreateDirectory(temp.Root);
        await File.WriteAllTextAsync(Path.Combine(temp.Root, "AGENTS.md"), "PROJECT_PRIVATE_BODY");
        var pipeline = CreatePipeline(new ContextAssemblyStore(), files);
        var request = CreateRequest("agent-1") with
        {
            UserMessage = "你好", WorkingDirectory = temp.Root,
            LoadedToolIds = new HashSet<string> { "search_tools", "agent_skill", "shell" }
        };
        var boot = await pipeline.AssembleAsync(request, default);
        StringAssert.Contains(boot.UserContextPrefix, "[装配约t");
        StringAssert.Contains(boot.SystemPrompt, "PATH可见=");
        StringAssert.Contains(boot.SystemPrompt, "AGENTS.md");
        Assert.IsFalse(boot.SystemPrompt.Contains("PROJECT_PRIVATE_BODY"));
        Assert.IsFalse(boot.SystemPrompt.Contains("Voice output protocol"));
        var voice = await pipeline.AssembleAsync(request with
        {
            UserMessage = "请朗读这段话", IsFirstMessage = false,
            SessionHistory = [new ChatMessage(ChatRole.User, boot.UserContextPrefix + "你好")]
        }, default);
        Assert.AreEqual(boot.SystemPrompt, voice.SystemPrompt);
        StringAssert.Contains(voice.UserContextPrefix, "Voice output protocol");
        Assert.IsFalse(voice.UserContextPrefix!.Contains("[装配约t"));
        var recovery = await pipeline.AssembleAsync(request with
        {
            IsFirstMessage = false,
            SessionHistory = [new ChatMessage(ChatRole.User, "<compacted-summary>完成一项</compacted-summary>")]
        }, default);
        StringAssert.Contains(recovery.UserContextPrefix, "恢复工作");
        StringAssert.Contains(recovery.UserContextPrefix, "L9-SKILL-CATALOG");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MainToolDirectory_FollowsDispatchPermissionsAndSurvivesCompaction(bool streaming)
    {
        using var temp = new TempDataRoot();
        var pipeline = CreatePipeline(new ContextAssemblyStore(), new AgentSkillFileService(temp.Paths));
        static LlmToolDefinition Tool(string name, string path, string purpose) => new()
        {
            Name = name, CatalogPath = path, ShortDescription = purpose,
            Description = "FULL_TOOL_DESCRIPTION", Parameters = new([], []),
        };
        var search = Tool("search_tools", "工具与技能/发现", "列出或加载工具");
        var git = Tool("git_status", "Git/状态与历史", "查看仓库状态");
        var file = Tool("file_read", "文件/读写", "读取文件");
        var request = CreateRequest("agent-1") with
        {
            ForStreaming = streaming, LoadedToolIds = new HashSet<string> { "search_tools" },
            ToolCatalog = [search, git, file],
        };
        var boot = await pipeline.AssembleAsync(request, default);
        var index = boot.UserContextPrefix!;
        StringAssert.Contains(index, "file_read 读取文件");
        StringAssert.Contains(index, "Git");
        StringAssert.Contains(index, "action=list");
        foreach (var hidden in new[] { "git_status", "查看仓库状态", "FULL_TOOL_DESCRIPTION", "manage_memory" })
            Assert.IsFalse((boot.SystemPrompt + index).Contains(hidden), hidden);
        var resumed = request with
        {
            IsFirstMessage = false, SessionHistory = [new(ChatRole.User, index + "hello")],
            LoadedToolIds = new HashSet<string> { "search_tools", "git_status" }, ToolCatalog = [git, search, file],
        };
        var warm = await pipeline.AssembleAsync(resumed, default);
        Assert.IsFalse(warm.UserContextPrefix?.Contains("L9-TOOL-CATALOG") == true);
        var revoked = await pipeline.AssembleAsync(resumed with { ToolCatalog = [search, file] }, default);
        StringAssert.Contains(revoked.UserContextPrefix, "L9-TOOL-CATALOG");
        Assert.IsFalse(revoked.UserContextPrefix!.Contains("Git"));
        var empty = await pipeline.AssembleAsync(resumed with { ToolCatalog = [], LoadedToolIds = new HashSet<string>() }, default);
        StringAssert.Contains(empty.UserContextPrefix, "当前无可用工具");
        Assert.IsFalse(empty.UserContextPrefix!.Contains("search_tools"));
        var compacted = await pipeline.AssembleAsync(resumed with
        {
            SessionHistory = [new(ChatRole.User, "<compact_summary>summary</compact_summary>")],
        }, default);
        StringAssert.Contains(compacted.UserContextPrefix, "file_read 读取文件");
    }

    [TestMethod]
    public async Task LongGuidanceKeepsSafetyRulesAndSupportsScopedFullRead()
    {
        using var temp = new TempDataRoot();
        var files = new AgentSkillFileService(temp.Paths);
        var text = "# 工作指南\n开场\n" + string.Concat(Enumerable.Repeat("某个专项操作的示例。\n", 160))
            + "## 边界\n禁止把私人消息发布到群聊。\n末尾的手册细节。";
        var dir = Directory.CreateDirectory(temp.Paths.AgentInstanceRoot("agent-1"));
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "AGENTS.md"), text);
        var brief = MainAgentContext.Project(text, "AGENTS", 200, true);
        Assert.IsTrue(brief.Length < text.Length);
        StringAssert.Contains(brief, "禁止把私人消息");
        StringAssert.Contains(brief, "action=guidance");
        Assert.AreEqual(text, MainAgentContext.Project(text, "AGENTS", 200, false));
        Assert.AreEqual(text, await files.ReadGuidanceAsync("agent-1", "AGENTS", default));
        Assert.AreNotEqual(text, await files.ReadGuidanceAsync("agent-2", "AGENTS", default));
        await Assert.ThrowsAsync<ArgumentException>(() => files.ReadGuidanceAsync("agent-1", "../secret", default));
        Assert.AreEqual("甲\n乙", MainAgentContext.OrganizePinned("甲\n乙\n甲"));
        Assert.AreEqual("fresh", MainAgentContext.UniqueBlocks("fresh\n\nfresh\n\n" + new string('a', 36), new string('a', 36)));
    }

    [TestMethod]
    public async Task LargeIndex_OnlyStarsResident_SearchIsLocalAndSurvivesRestart()
    {
        using var temp = new TempDataRoot();
        var files = new AgentSkillFileService(temp.Paths);
        for (var n = 0; n < 12; n++)
            await files.CreateAsync("agent-1", new AgentSkillCreateRequest
            {
                SkillId = $"task_{n}", Name = $"Task {n}", Summary = "summary " + n,
                Keywords = ["园艺"], SkillMarkdown = "BODY_MUST_STAY_PRIVATE"
            });
        var pipeline = CreatePipeline(new ContextAssemblyStore(), files);
        var request = CreateRequest("agent-1");
        var initial = await pipeline.AssembleAsync(request, default);
        StringAssert.Contains(initial.UserContextPrefix, "action=search");
        Assert.IsFalse(initial.UserContextPrefix!.Contains("summary 11"));
        await files.SetStarredAsync("agent-1", "task_11", true);
        var reopened = new AgentSkillFileService(temp.Paths);
        var index = await reopened.GetIndexAsync("agent-1");
        var results = LocalSkillDiscovery.Search(index.Skills, "园艺").ToList();
        Assert.AreEqual(8, results.Count);
        Assert.AreEqual("task_11", results[0].SkillId);
        Assert.AreEqual("task_1", LocalSkillDiscovery.Search(index.Skills, "task_1").First().SkillId);
        var after = await pipeline.AssembleAsync(request, default);
        StringAssert.Contains(after.UserContextPrefix, "summary 11");
        Assert.IsFalse(after.UserContextPrefix!.Contains("BODY_MUST_STAY_PRIVATE"));
        Assert.IsFalse(after.UserContextPrefix.Contains("summary 9"));
        Assert.AreEqual(initial.SystemPrompt, after.SystemPrompt);
        await files.SetEnabledAsync("agent-1", "task_11", false);
        Assert.IsFalse(LocalSkillDiscovery.Search((await files.GetIndexAsync("agent-1")).Skills, "task_11").Any());
        Assert.IsFalse((await pipeline.AssembleAsync(request, default)).UserContextPrefix!.Contains("summary 11"));
        await files.SetStarredAsync("agent-1", "task_11", false);
        Assert.IsFalse((await reopened.GetIndexAsync("agent-1")).Skills.Any(s => s.Starred));
        for (var n = 0; n < AgentSkillFileService.MaxStarredSkills; n++)
            await files.SetStarredAsync("agent-1", $"task_{n}", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.SetStarredAsync("agent-1", "task_9", true));
    }

    [TestMethod]
    public async Task AssembleAsync_Includes_Agent_Private_Skill_Index_Without_Full_Content()
    {
        using var temp = new TempDataRoot();
        var skillService = new AgentSkillFileService(temp.Paths);
        await skillService.CreateAsync("agent-1", new AgentSkillCreateRequest
        {
            SkillId = "daily_notes",
            Name = "Daily Notes",
            Version = "1.2.3",
            Summary = "Use this when writing daily notes.",
            Tags = ["notes", "workflow"],
            SkillMarkdown = "# Daily Notes\n\nFULL_SECRET_BODY_SHOULD_NOT_ENTER_CONTEXT",
        });
        await skillService.CreateAsync("agent-2", new AgentSkillCreateRequest
        {
            SkillId = "other_agent_skill",
            Name = "Other Agent Skill",
            Summary = "Must not leak.",
            SkillMarkdown = "OTHER_AGENT_SECRET",
        });
        var pipeline = CreatePipeline(new ContextAssemblyStore(), skillService);

        var result = await pipeline.AssembleAsync(CreateRequest("agent-1"), CancellationToken.None);

        StringAssert.Contains(result.SystemPrompt, "--- LAYER: SKILLS ---");
        StringAssert.Contains(result.UserContextPrefix, "Runtime-private SKILL index:");
        StringAssert.Contains(result.UserContextPrefix, "`daily_notes`");
        // 2026-08-22 冗余治理：索引行压缩为 skillId + 首句摘要；
        // Name/版本/path 不再进入索引（完整内容由 agent_skill 渐进加载）。
        StringAssert.Contains(result.UserContextPrefix, "Use this when writing daily notes.");
        // 2026-10-23 渐进性披露（对齐 Hermes L0 = name + 一句话 description）：
        // tags/keywords 只用于 Hub 检索与平台激活，模型不消费，且实测占目录体积 58%
        // ⇒ 一律不进入常驻上下文。此断言在收敛前必须失败（变异取红）。
        Assert.IsFalse(result.UserContextPrefix.Contains("tags=", StringComparison.Ordinal));
        Assert.IsFalse(result.UserContextPrefix.Contains("keywords=", StringComparison.Ordinal));
        Assert.IsFalse((result.SystemPrompt + result.UserContextPrefix).Contains("v1.2.3", StringComparison.Ordinal));
        Assert.IsFalse((result.SystemPrompt + result.UserContextPrefix).Contains("path=skills/daily_notes", StringComparison.Ordinal));
        Assert.IsFalse((result.SystemPrompt + result.UserContextPrefix).Contains("FULL_SECRET_BODY_SHOULD_NOT_ENTER_CONTEXT", StringComparison.Ordinal));
        Assert.IsFalse((result.SystemPrompt + result.UserContextPrefix).Contains("other_agent_skill", StringComparison.Ordinal));
        Assert.IsFalse((result.SystemPrompt + result.UserContextPrefix).Contains("OTHER_AGENT_SECRET", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AssembleAsync_Produces_Stable_Skill_Index_Layer_For_Unchanged_Index()
    {
        using var temp = new TempDataRoot();
        var skillService = new AgentSkillFileService(temp.Paths);
        await skillService.CreateAsync("agent-1", new AgentSkillCreateRequest
        {
            SkillId = "stable_skill",
            Name = "Stable Skill",
            Summary = "Stable summary.",
            SkillMarkdown = "Initial body.",
        });
        var pipeline = CreatePipeline(new ContextAssemblyStore(), skillService);
        var request = CreateRequest("agent-1");

        var first = await pipeline.AssembleAsync(request, CancellationToken.None);
        var second = await pipeline.AssembleAsync(request, CancellationToken.None);

        Assert.AreEqual(
            ExtractLayer(first.SystemPrompt, "--- LAYER: SKILLS ---", "--- LAYER: WORKSPACE ENVIRONMENT ---"),
            ExtractLayer(second.SystemPrompt, "--- LAYER: SKILLS ---", "--- LAYER: WORKSPACE ENVIRONMENT ---"));
    }

    [TestMethod]
    public async Task AssembleAsync_UsesPersistentConfigurationAgentWithoutCreatingTransientDirectory()
    {
        using var temp = new TempDataRoot();
        var skillService = new AgentSkillFileService(temp.Paths);
        await skillService.CreateAsync("persistent-agent", new AgentSkillCreateRequest
        {
            SkillId = "persistent_skill",
            Name = "Persistent Skill",
            Summary = "Owned by the configured Agent.",
            SkillMarkdown = "# Persistent Skill",
        });
        var pipeline = CreatePipeline(new ContextAssemblyStore(), skillService);
        var transientId = "parent-session-sub-1234abcd";
        var request = CreateRequest(transientId) with
        {
            ConfigurationAgentInstanceId = "persistent-agent",
        };

        var result = await pipeline.AssembleAsync(request, CancellationToken.None);

        StringAssert.Contains(result.UserContextPrefix, "`persistent_skill`");
        Assert.IsFalse(Directory.Exists(temp.Paths.AgentInstanceRoot(transientId)));
    }

    [TestMethod]
    public async Task CatalogUpdate_PreservesSystemAndHistory_AcrossTurnsAndColdAssembly()
    {
        using var temp = new TempDataRoot();
        var skills = new AgentSkillFileService(temp.Paths);
        await skills.CreateAsync("agent-1", new AgentSkillCreateRequest
        {
            SkillId = "original_skill", Name = "Original", Summary = "Original summary.", SkillMarkdown = "body",
        });
        var pipeline = CreatePipeline(new ContextAssemblyStore(), skills);
        var request = CreateRequest("agent-1");
        var first = await pipeline.AssembleAsync(request, CancellationToken.None);
        var originalUser = new ChatMessage(ChatRole.User, first.UserContextPrefix + "\n" + request.UserMessage);
        var history = new List<ChatMessage> { new(ChatRole.System, first.SystemPrompt), originalUser };
        var warm = await pipeline.AssembleAsync(request with { SessionHistory = history, IsFirstMessage = false }, CancellationToken.None);
        Assert.IsFalse((warm.UserContextPrefix ?? "").Contains("RUNTIME-CATALOG"));
        Assert.AreEqual(first.SystemPrompt, warm.SystemPrompt, "Catalog deduplication must not change the pinned-memory trim budget.");

        await skills.CreateAsync("agent-1", new AgentSkillCreateRequest
        {
            SkillId = "new_skill", Name = "New", Summary = "New required capability.", SkillMarkdown = "new body",
        });
        var updated = await pipeline.AssembleAsync(request with { SessionHistory = history, IsFirstMessage = false }, CancellationToken.None);
        Assert.AreEqual(first.SystemPrompt, updated.SystemPrompt, "Background updates must not invalidate the system prefix.");
        StringAssert.Contains(updated.UserContextPrefix, "`new_skill`");
        Assert.AreSame(originalUser, history[1], "Earlier model-visible messages must remain untouched.");
        history.Add(new(ChatRole.User, updated.UserContextPrefix + "\nnext"));

        // Recreate the assembler (restart), using recovered model-visible history.
        var restarted = CreatePipeline(new ContextAssemblyStore(), new AgentSkillFileService(temp.Paths));
        var recovered = await restarted.AssembleAsync(request with { SessionHistory = history, IsFirstMessage = false }, CancellationToken.None);
        Assert.AreEqual(first.SystemPrompt, recovered.SystemPrompt);
        Assert.IsFalse((recovered.UserContextPrefix ?? "").Contains("RUNTIME-CATALOG"));

        // A -> B -> A must emit the removal, even though old A is still visible.
        await skills.SetEnabledAsync("agent-1", "new_skill", false);
        var removed = await pipeline.AssembleAsync(request with { SessionHistory = history, IsFirstMessage = false }, CancellationToken.None);
        StringAssert.Contains(removed.UserContextPrefix, "RUNTIME-CATALOG L9-SKILL-CATALOG");
        Assert.IsFalse(removed.UserContextPrefix!.Contains("`new_skill`"));
        Assert.AreEqual(first.SystemPrompt, removed.SystemPrompt);

        // After compaction drops the actual catalogs, re-emit current facts, not a stale 'sent' flag.
        var compacted = await restarted.AssembleAsync(request with
        {
            SessionHistory = [new(ChatRole.System, first.SystemPrompt), new(ChatRole.User, "<compact_summary>work continues</compact_summary>")],
            IsFirstMessage = false,
        }, CancellationToken.None);
        StringAssert.Contains(compacted.UserContextPrefix, "`original_skill`");
        Assert.IsFalse(compacted.UserContextPrefix!.Contains("`new_skill`"));
        Assert.AreEqual(first.SystemPrompt, compacted.SystemPrompt);
    }

    [TestMethod]
    public void CatalogDedup_RequiresCompleteLatestBody_NotOnlyHashOrAssistantEcho()
    {
        var a = ContextPipeline.BuildCatalogUpdate([], "catalog A", "L9-TOOL-CATALOG")!;
        Assert.IsNotNull(ContextPipeline.BuildCatalogUpdate([new(ChatRole.Assistant, a)], "catalog A", "L9-TOOL-CATALOG"));
        Assert.IsNotNull(ContextPipeline.BuildCatalogUpdate([new(ChatRole.User, a.Replace("catalog A", "truncated"))], "catalog A", "L9-TOOL-CATALOG"));
        Assert.IsNull(ContextPipeline.BuildCatalogUpdate([new(ChatRole.User, a)], "catalog A", "L9-TOOL-CATALOG"));
    }

    private static string ExtractLayer(string prompt, string startMarker, string endMarker)
    {
        var start = prompt.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start);
        var end = prompt.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end <= start)
            Assert.Fail($"Expected marker '{endMarker}' after '{startMarker}'. start={start}, end={end}");
        return prompt[start..end];
    }

    private static ContextRequest CreateRequest(string agentInstanceId) => new()
    {
        Template = new AgentTemplateDefinition
        {
            TemplateId = "agent-template",
            Name = "Agent Template",
            TemplateType = AgentTemplateType.Task,
            SystemPrompt = "You are an agent.",
            Runtime = new RuntimeProfile { MaxContextTokens = 16000 },
        },
        WorkspaceId = "workspace-1",
        SessionId = "session-1",
        AgentTemplateId = "agent-template",
        UserMessage = "What skills are available?",
        AgentInstanceId = agentInstanceId,
        IsFirstMessage = true,
    };

    private static ContextPipeline CreatePipeline(ContextAssemblyStore store, AgentSkillFileService skillService)
    {
        var memory = new FakeMemoryEngine();
        var importantMemory = new Mock<IImportantMemoryService>();
        importantMemory.Setup(x => x.ReadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Concat(Enumerable.Repeat("Stable pinned fact. ", 1000)));
        var skillRegistry = new AgentSkillPackageRegistry();
        var sandbox = new SandboxExecutor(NullLogger<SandboxExecutor>.Instance);
        var skillRuntime = new SkillRuntime(Array.Empty<IAgentSkill>(), sandbox, NullLogger<SkillRuntime>.Instance);
        var workspaceProfile = new FakeWorkspaceProfileProvider();
        var promptBuilder = new SystemPromptBuilder(
            memory,
            skillRuntime,
            skillRegistry,
            NullLogger<SystemPromptBuilder>.Instance,
            new StartupEnvironmentInfo(),
            workspaceProfileProvider: workspaceProfile);

        return new ContextPipeline(
            memory,
            skillRuntime,
            skillRegistry,
            promptBuilder,
            new MemoryCache(new MemoryCacheOptions()),
            store,
            NullLogger<ContextPipeline>.Instance,
            new FakeExecutionEnvironmentProvider(),
            workspaceProfileProvider: workspaceProfile,
            agentSkillFileService: skillService,
            importantMemory: importantMemory.Object);
    }

    private sealed class TempDataRoot : IDisposable
    {
        public TempDataRoot()
        {
            Root = Path.Combine(Path.GetTempPath(), "pudding-context-skill-layer-tests", Guid.NewGuid().ToString("N"));
            Paths = PuddingDataPaths.FromRoot(Root);
        }

        public string Root { get; }
        public PuddingDataPaths Paths { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class FakeMemoryEngine : IMemoryEngine
    {
        public string? BuildMemoryContext(
            string sessionId,
            string? workspaceId,
            string? agentId,
            string? parentSessionId = null) => null;

        public Task<string?> RecallWithIntentAsync(
            string userMessage,
            string workspaceId,
            string agentId,
            string? sessionId = null,
            int maxTokens = 2000,
            CancellationToken ct = default) => Task.FromResult<string?>(null);

        public void WriteBack(
            string llmReply,
            string sessionId,
            string? workspaceId,
            string source,
            string? agentId = null,
            string? parentSessionId = null)
        {
        }

        public void ClearSession(string sessionId)
        {
        }
    }

    private sealed class FakeWorkspaceProfileProvider : IWorkspaceProfileProvider
    {
        public Task<string?> GetWorkspaceUserProfileAsync(string workspaceId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class FakeExecutionEnvironmentProvider : IExecutionEnvironmentProvider
    {
        public string OsDescription => "TestOS";
        public string OsArchitecture => "X64";
        public string RuntimeVersion => "10.0";
        public string AppBaseDirectory => "E:\\app";
        public string PathSeparator => "\\";
        public bool IsContainer => false;
        public string DefaultShell => "powershell";
        public string EnvironmentFingerprint => "test-env";
        public string? GetWorkspaceRoot(string workspaceId) => $"E:\\workspaces\\{workspaceId}";
    }
}
