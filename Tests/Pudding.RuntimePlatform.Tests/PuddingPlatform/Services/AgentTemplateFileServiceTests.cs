using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pudding.TestCommon;
using PuddingCode.Configuration;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class AgentTemplateFileServiceTests
{
    [TestMethod]
    public async Task TemplateRoundTrip_ShouldPreserveAllEditableGlobalTemplateFields()
    {
        using var temp = TemporaryDirectory.Create();
        var service = await CreateServiceAsync(temp.Path);

        var request = CreateRequest(
            preferredProviderId: "mimo",
            preferredModelId: "mimo-v2.5-pro",
            memoryLlmProviderId: "mimo",
            memoryLlmModelId: "mimo-v2.5");

        await service.CreateTemplateAsync(request);

        var saved = await service.GetTemplateAsync("assistant");

        Assert.IsNotNull(saved);
        Assert.AreEqual("Assistant", saved.Name);
        Assert.AreEqual("system prompt", saved.SystemPrompt);
        Assert.AreEqual("{{input}}", saved.UserPromptTemplate);
        Assert.AreEqual("persona prompt", saved.PersonaPrompt);
        Assert.AreEqual("tools description", saved.ToolsDescription);
        Assert.AreEqual("bootstrap template", saved.BootstrapTemplate);
        Assert.AreEqual("agents prompt", saved.AgentsPrompt);
        Assert.AreEqual("memory prompt", saved.MemoryPrompt);
        Assert.AreEqual("mimo", saved.PreferredProviderId);
        Assert.AreEqual("mimo-v2.5-pro", saved.PreferredModelId);
        Assert.AreEqual("mimo", saved.MemoryLlmProviderId);
        Assert.AreEqual("mimo-v2.5", saved.MemoryLlmModelId);
        Assert.AreEqual("deep", saved.MemorySearchMode);
        Assert.AreEqual("high", saved.ReasoningEffort);
        Assert.AreEqual(8192, saved.MaxContextTokens);
        Assert.AreEqual(321, saved.MaxRounds);
        Assert.AreEqual(654, saved.MaxElapsedSeconds);
        Assert.AreEqual(42, saved.MaxToolCallsTotal);
        Assert.AreEqual("docker.xuanyuan.run/library/ubuntu:latest", saved.ContainerImage);
        Assert.AreEqual(10, saved.SortOrder);
        CollectionAssert.AreEqual(new[] { "cap-http-fetch", "cap-shell" }, saved.SelectedCapabilityIds);
        CollectionAssert.AreEqual(new[] { "skill-a", "skill-b" }, saved.SelectedSkillPackageIds);
        Assert.AreEqual("profile.conscious", saved.ConsciousProfileId);
        Assert.AreEqual("profile.subconscious", saved.SubconsciousProfileId);
        Assert.AreEqual("neutral", saved.AvatarId);
    }

    [TestMethod]
    public async Task CreateThenUpdate_ShouldPersistManifestTimestamps()
    {
        using var temp = TemporaryDirectory.Create();
        var service = await CreateServiceAsync(temp.Path);

        var created = await service.CreateTemplateAsync(CreateRequest("mimo", "mimo-v2.5-pro", "mimo", "mimo-v2.5"));
        var createdAt = created.CreatedAt;
        var createdUpdatedAt = created.UpdatedAt;

        Assert.AreEqual(createdAt, createdUpdatedAt);

        await Task.Delay(20);

        var updated = await service.UpdateTemplateAsync(
            "assistant",
            CreateRequest("mimo", "mimo-v2.5-pro", "mimo", "mimo-v2.5") with { Name = "Assistant v2" });

        Assert.AreEqual(createdAt, updated.CreatedAt);
        Assert.IsTrue(updated.UpdatedAt >= createdUpdatedAt);
        Assert.AreEqual("Assistant v2", updated.Name);
    }

    [TestMethod]
    public async Task InvalidAvatarId_ShouldFallbackToDefaultAvatarAndLogWarning()
    {
        using var temp = TemporaryDirectory.Create();
        var logger = new TestLogger<AgentTemplateFileService>();
        var service = await CreateServiceAsync(temp.Path, logger);

        await service.CreateTemplateAsync(
            CreateRequest("mimo", "mimo-v2.5-pro", "mimo", "mimo-v2.5") with { AvatarId = "avatar-missing" });

        var saved = await service.GetTemplateAsync("assistant");

        Assert.IsNotNull(saved);
        Assert.AreEqual("neutral", saved.AvatarId);
        Assert.AreEqual("/assets/agent-avatars/agent-avatar-neutral.png", saved.AvatarUrl);
        Assert.IsTrue(logger.WarningMessages.Any(m => m.Contains("avatar-missing", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task LegacyManifestWithoutTimestamps_ShouldUseStableFileTimes()
    {
        using var temp = TemporaryDirectory.Create();
        var service = await CreateServiceAsync(temp.Path);
        var templateDir = PuddingDataPaths.FromRoot(temp.Path).AgentTemplateRoot("legacy");
        Directory.CreateDirectory(templateDir);
        var manifestPath = Path.Combine(templateDir, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            """
            {
              "templateId": "legacy",
              "name": "Legacy",
              "role": "Service",
              "maxContextTokens": 8192,
              "isEnabled": true
            }
            """);
        var createdAt = new DateTime(2026, 5, 24, 1, 2, 3, DateTimeKind.Utc);
        var updatedAt = new DateTime(2026, 5, 24, 4, 5, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(manifestPath, createdAt);
        File.SetLastWriteTimeUtc(manifestPath, updatedAt);

        var first = await service.GetTemplateAsync("legacy");
        await Task.Delay(20);
        var second = await service.GetTemplateAsync("legacy");

        Assert.IsNotNull(first);
        Assert.IsNotNull(second);
        Assert.AreEqual(first.CreatedAt, second.CreatedAt);
        Assert.AreEqual(first.UpdatedAt, second.UpdatedAt);
        Assert.AreEqual(new DateTimeOffset(createdAt), first.CreatedAt);
        Assert.AreEqual(new DateTimeOffset(updatedAt), first.UpdatedAt);
    }

    [TestMethod]
    public async Task ListPresetTemplates_ShouldReadFlatJsonPresetFiles()
    {
        using var temp = TemporaryDirectory.Create();
        var presetRoot = Path.Combine(temp.Path, "software-output", "default-data", "agent-template-presets");
        var service = await CreateServiceAsync(temp.Path, presetTemplatesRoot: presetRoot);
        await WritePresetJsonAsync(presetRoot, "general-assistant", "通用助手", "Service", 0);
        await WritePresetJsonAsync(presetRoot, "research-assistant", "研究助手", "Service", 10);
        await WritePresetJsonAsync(presetRoot, "code-assistant", "代码助手", "Service", 20);
        await WritePresetJsonAsync(presetRoot, "workspace-audit-assistant", "审计助手", "Audit", 30);

        var presets = await service.ListPresetTemplatesAsync();

        CollectionAssert.AreEqual(
            new[] { "通用助手", "研究助手", "代码助手", "审计助手" },
            presets.Select(p => p.Name).ToArray());
        Assert.AreEqual("Audit", presets.Single(p => p.TemplateId == "workspace-audit-assistant").Role);
        Assert.IsTrue(presets.All(p => p.IsBuiltIn));
    }

    [TestMethod]
    public async Task ImportPresetTemplate_ShouldCreateFileBackedGlobalTemplate()
    {
        using var temp = TemporaryDirectory.Create();
        var presetRoot = Path.Combine(temp.Path, "software-output", "default-data", "agent-template-presets");
        var service = await CreateServiceAsync(temp.Path, presetTemplatesRoot: presetRoot);
        await WritePresetJsonAsync(
            presetRoot,
            "workspace-audit-assistant",
            "审计助手",
            "Audit",
            30,
            personaPrompt: "你负责在工作空间内审计其他 Agent 的执行过程。");

        var imported = await service.ImportPresetTemplateAsync("workspace-audit-assistant");
        var saved = await service.GetTemplateAsync("workspace-audit-assistant");

        Assert.AreEqual("审计助手", imported.Name);
        Assert.AreEqual("Audit", imported.Role);
        Assert.IsTrue(imported.IsBuiltIn);
        Assert.IsNotNull(saved);
        Assert.AreEqual("你负责在工作空间内审计其他 Agent 的执行过程。", saved.PersonaPrompt);
        Assert.IsTrue(File.Exists(Path.Combine(temp.Path, "agent-templates", "workspace-audit-assistant", "manifest.json")));
    }

    [TestMethod]
    public async Task GeneralAssistantPresetSupportsUserSharedTabs()
    {
        using var temp = TemporaryDirectory.Create();
        var presetRoot = Path.Combine(RepoLayout.Root, "Source", "PuddingHost", "default-data", "agent-template-presets");
        var service = await CreateServiceAsync(temp.Path, presetTemplatesRoot: presetRoot);
        await service.ImportPresetTemplateAsync("general-assistant");
        var saved = await service.GetTemplateAsync("general-assistant");
        Assert.IsNotNull(saved);
        Assert.Contains("cap-browser-extension", saved.SelectedCapabilityIds);
        StringAssert.Contains(saved.ToolsDescription, "browser_extension");
    }

    [TestMethod]
    public async Task ImportRepoGeneralAssistantPreset_GrantsAndDescribesCliQuota()
    {
        using var temp = TemporaryDirectory.Create();
        var presetRoot = Path.Combine(RepoLayout.Root, "Source", "PuddingHost", "default-data", "agent-template-presets");
        var service = await CreateServiceAsync(temp.Path, presetTemplatesRoot: presetRoot);

        await service.ImportPresetTemplateAsync("general-assistant");
        var saved = await service.GetTemplateAsync("general-assistant");

        Assert.IsNotNull(saved);
        Assert.Contains("cap-cli-quota", saved.SelectedCapabilityIds);
        StringAssert.Contains(saved.ToolsDescription, "cli_quota");
    }

    // ── 仓库卫生纪律条款注入断言（任务 a543e4bb / 蜜糖门禁 C1-C4）──────────

    /// <summary>
    /// 仓库 default-data/agent-template-presets/general-assistant.json 的 agentsPrompt
    /// 必须包含 4.1 通用版条款（主代理提示词内容生效源）。
    /// 直接读取仓库内的真实 preset 文件验证，确保与代码模板同步。
    /// </summary>
    [TestMethod]
    public void RepoGeneralAssistantPreset_AgentsPrompt_Contains_RepoHygieneClause()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Agents.md")))
            root = root.Parent;
        Assert.IsNotNull(root, "Repository root not found");
        var fullPath = Path.Combine(root.FullName, "Source", "PuddingHost", "default-data",
            "agent-template-presets", "general-assistant.json");
        Assert.IsTrue(File.Exists(fullPath), $"preset not found: {fullPath}");

        var json = File.ReadAllText(fullPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var agentsPrompt = doc.RootElement.GetProperty("agentsPrompt").GetString();
        Assert.IsNotNull(agentsPrompt);

        StringAssert.Contains(agentsPrompt, "## 仓库卫生纪律（提交前强制自检）");
        StringAssert.Contains(agentsPrompt, "一、产物与源码分离");
        StringAssert.Contains(agentsPrompt, "二、临时文件纪律");
        StringAssert.Contains(agentsPrompt, "三、提交前自检清单（每项都必须执行，缺一不可）");
        StringAssert.Contains(agentsPrompt, "四、大文件与二进制警觉");
        StringAssert.Contains(agentsPrompt, "使用 `git add <明确文件路径列表>` 精确暂存，禁止裸 `git add -A` / `git add .`");
    }

    private static async Task<AgentTemplateFileService> CreateServiceAsync(
        string root,
        ILogger<AgentTemplateFileService>? logger = null,
        string? presetTemplatesRoot = null)
    {
        using var avatarFixture = new AvatarCatalogTestFixture();
        var avatarCatalog = avatarFixture.Catalog;
        return new AgentTemplateFileService(
            PuddingDataPaths.FromRoot(root),
            avatarCatalog,
            logger ?? NullLogger<AgentTemplateFileService>.Instance,
            presetTemplatesRoot);
    }

    private static UpsertGlobalAgentTemplateRequest CreateRequest(
        string? preferredProviderId,
        string? preferredModelId,
        string? memoryLlmProviderId,
        string? memoryLlmModelId) =>
        new(
            TemplateId: "assistant",
            Name: "Assistant",
            Description: "template description",
            Role: "Service",
            SystemPrompt: "system prompt",
            UserPromptTemplate: "{{input}}",
            PreferredProviderId: preferredProviderId,
            PreferredModelId: preferredModelId,
            MaxContextTokens: 8192,
            ContainerImage: "docker.xuanyuan.run/library/ubuntu:latest",
            SelectedCapabilityIds: ["cap-http-fetch", "cap-shell"],
            SelectedSkillPackageIds: ["skill-a", "skill-b"],
            IsEnabled: true,
            SortOrder: 10,
            PersonaPrompt: "persona prompt",
            ToolsDescription: "tools description",
            BootstrapTemplate: "bootstrap template",
            AvatarId: "avatar-neutral",
            MemoryLlmProviderId: memoryLlmProviderId,
            MemoryLlmModelId: memoryLlmModelId,
            MemorySearchMode: "deep",
            ReasoningEffort: "high",
            MaxRounds: 321,
            MaxElapsedSeconds: 654,
            MaxToolCallsTotal: 42,
            ConsciousProfileId: "profile.conscious",
            SubconsciousProfileId: "profile.subconscious",
            AgentsPrompt: "agents prompt",
            MemoryPrompt: "memory prompt");

    private static async Task WritePresetJsonAsync(
        string presetRoot,
        string templateId,
        string name,
        string role,
        int sortOrder,
        string? personaPrompt = null)
    {
        Directory.CreateDirectory(presetRoot);
        await File.WriteAllTextAsync(
            Path.Combine(presetRoot, $"{templateId}.json"),
            $$"""
            {
              "templateId": "{{templateId}}",
              "name": "{{name}}",
              "description": "{{name}} preset",
              "role": "{{role}}",
              "systemPrompt": "system prompt",
              "personaPrompt": {{(personaPrompt is null ? "null" : $"\"{personaPrompt}\"")}},
              "selectedCapabilityIds": ["cap-http-fetch"],
              "selectedSkillPackageIds": [],
              "memorySearchMode": "deep",
              "maxContextTokens": 8192,
              "maxRounds": 200,
              "maxElapsedSeconds": 1200,
              "maxToolCallsTotal": 100,
              "isEnabled": true,
              "sortOrder": {{sortOrder}},
              "avatarId": "avatar-neutral"
            }
            """);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private TemporaryDirectory(string path) => Path = path;

        public string Path { get; }

        public static TemporaryDirectory Create()
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "pudding-agent-template-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TemporaryDirectory(path);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> WarningMessages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;

            WarningMessages.Add(formatter(state, exception));
        }
    }
}
