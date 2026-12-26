using System.Text.Json;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class AgentRuntimeProfileResolverTests
{
    [TestMethod]
    public async Task ResolveRoleAsync_UsesAgentInstanceBindings_ForSubconsciousAndDeveloper()
    {
        using var temp = new TempDirectory();
        var paths = PuddingDataPaths.FromRoot(temp.Path);
        var agentRoot = paths.AgentInstanceRoot("agent-1");
        Directory.CreateDirectory(agentRoot);
        await File.WriteAllTextAsync(Path.Combine(agentRoot, "manifest.json"), """
            {
              "agentInstanceId": "agent-1",
              "templateId": "general-assistant",
              "workspaceId": "workspace-1",
              "memorySearchMode": "deep",
              "maxReplyTokens": 4096,
              "memoryLlmProviderId": "deepseek",
              "memoryLlmModelId": "deepseek-v4-flash",
              "developerModel": "qwen/qwen3.8-max-preview"
            }
            """);

        var resolver = new AgentLLMConfigResolver(
            templateFileService: null!,
            new AgentProfileProvider(paths),
            CreateRoleConfigService(),
            NullLogger<AgentLLMConfigResolver>.Instance);

        var subconscious = await resolver.ResolveRoleAsync(
            "workspace-1",
            "agent-1",
            AgentLlmRoleIds.Subconscious);
        var developer = await resolver.ResolveRoleAsync(
            "workspace-1",
            "agent-1",
            AgentLlmRoleIds.Developer);

        Assert.AreEqual("deepseek", subconscious.ProviderId);
        Assert.AreEqual("deepseek-v4-flash", subconscious.ModelId);
        Assert.AreEqual("deepseek-v4-flash", subconscious.Config.ModelId);
        Assert.AreEqual("agent:agent-1:subconscious", subconscious.ProfileId);
        Assert.AreEqual("qwen", developer.ProviderId);
        Assert.AreEqual("qwen3.8-max-preview", developer.ModelId);
        Assert.AreEqual(983_616, developer.Config.MaxInputTokens);
        Assert.AreEqual(65_000, developer.Config.MaxOutputTokens);
    }

    [TestMethod]
    public async Task ResolveRoleAsync_MissingSubconsciousBinding_FailsWithoutFallback()
    {
        using var temp = new TempDirectory();
        var paths = PuddingDataPaths.FromRoot(temp.Path);
        var agentRoot = paths.AgentInstanceRoot("agent-1");
        Directory.CreateDirectory(agentRoot);
        await File.WriteAllTextAsync(Path.Combine(agentRoot, "manifest.json"), """
            {
              "agentInstanceId": "agent-1",
              "templateId": "general-assistant",
              "workspaceId": "workspace-1",
              "preferredProviderId": "deepseek",
              "preferredModelId": "deepseek-v4-pro"
            }
            """);

        var resolver = new AgentLLMConfigResolver(
            templateFileService: null!,
            new AgentProfileProvider(paths),
            CreateRoleConfigService(),
            NullLogger<AgentLLMConfigResolver>.Instance);

        var error = await Assert.ThrowsExactlyAsync<AgentConfigurationException>(() =>
            resolver.ResolveRoleAsync("workspace-1", "agent-1", AgentLlmRoleIds.Subconscious));

        StringAssert.Contains(error.Message, "missing the provider/model binding");
        StringAssert.Contains(error.Message, "subconscious");
    }

    [TestMethod]
    public void ResolveConsciousLlm_Uses_Manifest_Provider_Model_Pair()
    {
        // Old on-disk agent caps must no longer override the resource pool model.
        var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>("""
            {"agentInstanceId":"agent-1","preferredProviderId":"qwen",
             "preferredModelId":"qwen-max","reasoningEffort":"high","maxReplyTokens":4096}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var route = AgentRuntimeProfileResolver.ResolveConsciousLlm(
            manifest,
            manifest.AgentInstanceId,
            @"D:\data\agents\agent-1\manifest.json",
            CreateConfigService());

        Assert.AreEqual("qwen", route.ProviderId);
        Assert.AreEqual("qwen-max", route.ModelId);
        Assert.AreEqual("qwen-max", route.Config.ModelId);
        Assert.AreEqual("high", route.Config.ReasoningEffort);
        Assert.AreEqual(983_616, route.Config.MaxInputTokens);
        Assert.AreEqual(65_000, route.Config.MaxOutputTokens);
        Assert.IsNull(route.ProfileId);
    }

    [TestMethod]
    public void ResolveConsciousLlm_Missing_Manifest_Provider_FailsClosed()
    {
        var error = Assert.ThrowsExactly<AgentConfigurationException>(() =>
            AgentRuntimeProfileResolver.ResolveConsciousLlm(
                new AgentInstanceManifest
                {
                    AgentInstanceId = "agent-1",
                    PreferredModelId = "qwen-max",
                },
                "agent-1",
                @"D:\data\agents\agent-1\manifest.json",
                CreateConfigService()));

        Assert.AreEqual(TerminalErrorCodes.AgentConfigurationInvalid, error.ErrorCode);
        StringAssert.Contains(error.Message, "preferredProviderId");
        StringAssert.Contains(error.Message, "manifest.json");
    }

    [TestMethod]
    public void ResolveConsciousLlm_Missing_Manifest_Model_FailsClosed()
    {
        var error = Assert.ThrowsExactly<AgentConfigurationException>(() =>
            AgentRuntimeProfileResolver.ResolveConsciousLlm(
                new AgentInstanceManifest
                {
                    AgentInstanceId = "agent-1",
                    PreferredProviderId = "qwen",
                },
                "agent-1",
                @"D:\data\agents\agent-1\manifest.json",
                CreateConfigService()));

        Assert.AreEqual(TerminalErrorCodes.AgentConfigurationInvalid, error.ErrorCode);
        StringAssert.Contains(error.Message, "preferredModelId");
        StringAssert.Contains(error.Message, "manifest.json");
    }

    [TestMethod]
    public void ResolveConsciousLlm_Invalid_Manifest_Model_Does_Not_Fallback()
    {
        var error = Assert.ThrowsExactly<AgentConfigurationException>(() =>
            AgentRuntimeProfileResolver.ResolveConsciousLlm(
                new AgentInstanceManifest
                {
                    AgentInstanceId = "agent-1",
                    PreferredProviderId = "qwen",
                    PreferredModelId = "missing-model",
                },
                "agent-1",
                @"D:\data\agents\agent-1\manifest.json",
                CreateConfigService()));

        Assert.AreEqual(TerminalErrorCodes.AgentConfigurationInvalid, error.ErrorCode);
        StringAssert.Contains(error.Message, "missing-model");
        StringAssert.Contains(error.Message, "No fallback model was selected");
    }

    [TestMethod]
    public async Task ResolveAsync_UsesResourcePoolLimit_IgnoringOldRoleBindingLimit()
    {
        var binding = JsonSerializer.Deserialize<AgentLlmBinding>("""
            {"providerId":"qwen","modelId":"qwen-max","maxReplyTokens":128}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var resolver = new AgentLLMConfigResolver(null!, null!, CreateConfigService(),
            NullLogger<AgentLLMConfigResolver>.Instance);
        var route = await resolver.ResolveAsync(binding);
        Assert.AreEqual(65_000, route!.Config!.MaxOutputTokens);
    }

    [TestMethod]
    [DataRow(true, "gpt-cli", "removed-model")]
    [DataRow(true, null, "removed-model")]
    [DataRow(true, null, null)]
    [DataRow(false, "gpt-cli", "removed-model")]
    [DataRow(false, "gpt-cli", null)]
    [DataRow(true, null, "qwen-max")]
    public async Task ResolveAsync_CliSkipsApiRoute(bool binding, string? cliModel, string? apiModel)
    {
        using var temp = new TempDirectory();
        var resolver = await CreateResolverAsync(temp.Path, new AgentInstanceManifest
        {
            CliBinding = binding ? new("desk", "owner") : null,
            CliModelId = cliModel,
            PreferredProviderId = apiModel is null ? null : "qwen",
            PreferredModelId = apiModel,
            SystemPrompt = "keep this prompt",
        });

        var profile = await resolver.ResolveAsync("workspace-1", "agent-1");

        Assert.IsTrue(profile.UsesCli);
        Assert.IsNull(profile.LlmConfig);
        Assert.IsNull(profile.PreferredProviderId);
        Assert.IsNull(profile.PreferredModelId);
        Assert.AreEqual("main-session", profile.MainSessionId);
        Assert.AreEqual("keep this prompt", profile.SystemPrompt);
    }

    [TestMethod]
    [DataRow(null, "removed-model")]
    [DataRow("  ", null)]
    public async Task ResolveAsync_ApiStillRequiresRegisteredModel(string? cliModel, string? apiModel)
    {
        using var temp = new TempDirectory();
        var resolver = await CreateResolverAsync(temp.Path, new AgentInstanceManifest
        {
            CliModelId = cliModel, PreferredProviderId = "qwen", PreferredModelId = apiModel,
        });

        var error = await Assert.ThrowsExactlyAsync<AgentConfigurationException>(
            () => resolver.ResolveAsync("workspace-1", "agent-1"));
        StringAssert.Contains(error.Message, "preferredModelId");
    }

    [TestMethod]
    public async Task ResolveAsync_ApiKeepsRegisteredRoute()
    {
        using var temp = new TempDirectory();
        var resolver = await CreateResolverAsync(temp.Path, new AgentInstanceManifest
        {
            PreferredProviderId = "qwen", PreferredModelId = "qwen-max",
        });

        var profile = await resolver.ResolveAsync("workspace-1", "agent-1");

        Assert.IsFalse(profile.UsesCli);
        Assert.AreEqual("qwen", profile.PreferredProviderId);
        Assert.AreEqual("qwen-max", profile.PreferredModelId);
        Assert.AreEqual("qwen-max", profile.LlmConfig?.ModelId);
    }

    [TestMethod]
    [DataRow(true, null, true)]
    [DataRow(false, null, false)]
    [DataRow(true, "TaskBound", false)]
    public async Task ResidentCollaborationDoesNotRequireAgentAdministration(bool tools, string? lifecycle, bool allowed)
    {
        using var temp = new TempDirectory();
        var resolver = await CreateResolverAsync(temp.Path, new AgentInstanceManifest
        {
            PreferredProviderId = "qwen", PreferredModelId = "qwen-max", Lifecycle = lifecycle,
            Capabilities = new() { AllowTools = tools, AllowedToolIds = ["cap-read"] }
        }, new CollaborationTools());
        var profile = await resolver.ResolveAsync("workspace-1", "agent-1");
        var names = profile.ToolDefinitions!.Select(t => t.Name).ToArray();
        foreach (var tool in new[] { "manage_tasks", "list_agents", "send_message", "receive_messages", "hub_peek_peer", "hub_steer_peer", "task_claim" })
            Assert.AreEqual(allowed, names.Contains(tool), tool);
        Assert.DoesNotContain("manage_agents", names);
    }

    private sealed class CollaborationTools : IPuddingToolCatalogService
    {
        public IReadOnlyList<ToolDescriptor> ListTools(bool enabledByDefaultOnly = false) =>
            new[] { "read", "manage_tasks", "manage_agents", "list_agents", "send_message", "receive_messages", "hub_peek_peer", "hub_steer_peer", "task_claim" }
                .Select(id => new ToolDescriptor { ToolId = id, Name = id, Description = id }).ToArray();
    }

    private static async Task<AgentRuntimeProfileResolver> CreateResolverAsync(string root, AgentInstanceManifest manifest,
        IPuddingToolCatalogService? catalog = null)
    {
        var paths = PuddingDataPaths.FromRoot(root);
        var directory = Directory.CreateDirectory(paths.AgentInstanceRoot("agent-1"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "manifest.json"),
            JsonSerializer.Serialize(manifest with { AgentInstanceId = "agent-1", WorkspaceId = "workspace-1" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                }));
        return new AgentRuntimeProfileResolver(new AgentCatalog(), new AgentProfileProvider(paths),
            CreateConfigService(), null!, null!, catalog ?? new EmptyTools(),
            new PuddingRuntime.Services.Tools.ToolPermissionPolicyService(), NullLogger<AgentRuntimeProfileResolver>.Instance);
    }

    private sealed class AgentCatalog : IWorkspaceAgentCatalog
    {
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkspaceAgentDto>>([
                new("agent-1", "agent-1", null, null, null, null, "general-assistant", "main-session",
                    null, null, null, true, false, default, default)
            ]);
    }

    private sealed class EmptyTools : IPuddingToolCatalogService
    {
        public IReadOnlyList<ToolDescriptor> ListTools(bool enabledByDefaultOnly = false) => [];
    }

    private static ILlmConfigService CreateConfigService()
        => new PuddingFileLlmConfigService(new PuddingLlmProvidersConfig
        {
            Providers =
            [
                new PuddingLlmProviderConfig
                {
                    ProviderId = "qwen",
                    Name = "Qwen",
                    BaseUrl = "https://example.invalid/v1",
                    IsEnabled = true,
                    Models =
                    [
                        new PuddingLlmModelConfig
                        {
                            ModelId = "qwen-max",
                            Name = "Qwen Max",
                            MaxContextTokens = 1_000_000,
                            MaxInputTokens = 983_616,
                            MaxOutputTokens = 65_000,
                            IsDeprecated = false,
                        },
                    ],
                },
            ],
        });

    private static ILlmConfigService CreateRoleConfigService()
        => new PuddingFileLlmConfigService(new PuddingLlmProvidersConfig
        {
            Providers =
            [
                new PuddingLlmProviderConfig
                {
                    ProviderId = "deepseek",
                    Name = "DeepSeek",
                    BaseUrl = "https://deepseek.invalid/v1",
                    IsEnabled = true,
                    Models =
                    [
                        new PuddingLlmModelConfig { ModelId = "deepseek-v4-flash" },
                        new PuddingLlmModelConfig { ModelId = "deepseek-v4-pro" },
                    ],
                },
                new PuddingLlmProviderConfig
                {
                    ProviderId = "qwen",
                    Name = "Qwen",
                    BaseUrl = "https://qwen.invalid/v1",
                    IsEnabled = true,
                    Models =
                    [
                        new PuddingLlmModelConfig
                        {
                            ModelId = "qwen3.8-max-preview",
                            MaxContextTokens = 1_000_000,
                            MaxInputTokens = 983_616,
                            MaxOutputTokens = 65_000,
                        },
                    ],
                },
            ],
        });

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "pudding-agent-role-route-tests",
            Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
