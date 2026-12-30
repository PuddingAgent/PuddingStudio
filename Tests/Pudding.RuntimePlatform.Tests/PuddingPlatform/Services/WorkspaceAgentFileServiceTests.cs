using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;
using PuddingCode.Configuration;
using PuddingCode.Abstractions;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class WorkspaceAgentFileServiceTests
{
    [TestMethod]
    public async Task AuthoringBackend_ForwardsDeniedBindingBeforePublishingAnAgent()
    {
        var root = Directory.CreateTempSubdirectory("agent-permission-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var node = Guid.NewGuid().ToString("D");
            var bindings = new Moq.Mock<PuddingCode.Runtime.INodeBindings>();
            bindings.Setup(x => x.BindNew("test", Moq.It.IsAny<string>(), node, false))
                .Throws<UnauthorizedAccessException>();
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance, nodes: bindings.Object);
            var backend = new PuddingPlatform.Services.Agents.WorkspaceAgentAuthoringBackend(service, paths);
            var request = new Pudding.Api.Contracts.CreateAgentRequest("op", "test", "general-assistant", 1, "sample",
                NodeBinding: node);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
                await backend.CreateAsync("test", request, canBindNode: false));
            bindings.Verify(x => x.BindNew("test", Moq.It.IsAny<string>(), node, false), Moq.Times.Once());
            var created = await backend.CreateAsync("test", request, canBindNode: true);
            bindings.Verify(x => x.BindNew("test", created.AgentId, node, true), Moq.Times.Once());
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task NodeBindingIsReservedBeforePublicationAndReleasedOnDelete()
    {
        var root = Directory.CreateTempSubdirectory("agent-node-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var nodes = new Moq.Mock<PuddingCode.Runtime.INodeBindings>();
            var node = Guid.NewGuid().ToString("D");
            nodes.Setup(x => x.AgentNode("test", Moq.It.IsAny<string>())).Returns(node);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance, nodes: nodes.Object);
            var agent = await service.CreateAgentAsync("test",
                new("sample", null, null, null, null, null, null, null, null, NodeBinding: node), canBindNode: true);
            nodes.Verify(x => x.BindNew("test", agent.AgentId, node, true), Moq.Times.Once());
            Assert.AreEqual(node, agent.NodeBinding);
            Assert.AreEqual(node, (await service.GetAgentAsync("test", agent.AgentId))!.NodeBinding);
            await service.DeleteAgentAsync("test", agent.AgentId);
            nodes.Verify(x => x.Release("test", agent.AgentId), Moq.Times.Once());
        }
        finally { root.Delete(true); }
    }

    private sealed class ManagementCatalog : IPuddingToolCatalogService
    {
        public IReadOnlyList<ToolDescriptor> ListTools(bool enabledByDefaultOnly = false) =>
            new[] { "read", "manage_tasks", "manage_agents" }.Select(id =>
                new ToolDescriptor { ToolId = id, Name = id, Description = id }).ToArray();
    }

    [TestMethod]
    public async Task ManagementGrant_DefaultsAndStaleEditsDoNotChangeGrant()
    {
        var root = Directory.CreateTempSubdirectory("grant-default-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            using var services = new ServiceCollection()
                .AddSingleton<IMemoryLibraryAdminService>(new RecordingMemoryLibraryAdminService())
                .AddSingleton<IPuddingToolCatalogService>(new ManagementCatalog())
                .AddSingleton<IToolPermissionPolicyService, ToolPermissionPolicyService>().BuildServiceProvider();
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance);
            var agent = await service.CreateAgentAsync("test", new("sample", null, null, null, null, null, null, null, null));
            CollectionAssert.AreEqual(new[] { "cap-read" }, agent.SelectedCapabilityIds);
            var edit = new UpdateWorkspaceAgentRequest("sample", null, null, null, null, null, null, null, null, true,
                SelectedCapabilityIds: ["cap-other"]);
            await service.SetManagementGrantAsync("test", agent.AgentId, true, operatorUserId: "admin");
            var saved = await service.UpdateAgentAsync("test", agent.AgentId, edit, actorId: "writer");
            CollectionAssert.AreEquivalent(new[] { "cap-other", "cap-manage-agents" }, saved.SelectedCapabilityIds);
            await service.SetManagementGrantAsync("test", agent.AgentId, false, operatorUserId: "admin");
            saved = await service.UpdateAgentAsync("test", agent.AgentId,
                edit with { SelectedCapabilityIds = saved.SelectedCapabilityIds }, actorId: "admin");
            CollectionAssert.AreEqual(new[] { "cap-other" }, saved.SelectedCapabilityIds);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ManagementGrant_AtomicWritePreservesModelsPromptsAndUnrelatedFields()
    {
        var root = Directory.CreateTempSubdirectory("grant-atomic-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var agent = await service.CreateAgentAsync("test", new("sample", null, null, null, null, null, null, "provider", "model",
                SystemPrompt: "system", SoulMdContent: "soul", AgentsMdContent: "agents", HeartbeatPrompt: "heartbeat",
                ReasoningEffort: "high", ExplorerModel: "p/e", ResearcherModel: "p/r", PlannerModel: "p/p",
                ReviewerModel: "p/check", DeveloperModel: "p/dev", DeployerModel: "p/deploy", TesterModel: "p/t"));
            var id = agent.AgentId;
            var dir = paths.AgentInstanceRoot(id);
            var path = Path.Combine(dir, "manifest.json");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
            var original = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(path), json)! with
            {
                ChannelIds = ["chat"], CliModelId = "cli", ModelPolicy = new(42),
                ConfigurationControl = JsonSerializer.SerializeToElement(new { revision = 3 }),
                Capabilities = new()
                {
                    AllowTools = false, AllowFileWrite = true, AllowNetworkAccess = true, AllowShellExecution = true,
                    AllowedToolNames = ["read"], AllowedToolIds = ["CAP-MANAGE-TASKS", "cap-X", "cap-manage-tasks"]
                }
            };
            File.WriteAllText(path, JsonSerializer.Serialize(original, json));
            var untouched = new[] { paths.AgentInstanceConfigFile(id, "llm.json"), paths.WorkspaceAgentRefFile("test", id),
                Path.Combine(dir, "SOUL.md"), Path.Combine(dir, "AGENTS.md"), Path.Combine(dir, "heartbeatPrompt.md") }
                .ToDictionary(file => file, file => (Bytes: File.ReadAllBytes(file), Time: File.GetLastWriteTimeUtc(file)));
            var allowTools = false;
            foreach (var enabled in new[] { false, true, true, false, false })
            {
                var result = await service.SetManagementGrantAsync("test", id, enabled, operatorUserId: "admin");
                allowTools |= enabled;
                List<string> ids = enabled ? ["cap-X", "cap-manage-agents"] : ["cap-X"];
                CollectionAssert.AreEqual(ids, result.SelectedCapabilityIds);
                var expected = original with { Capabilities = original.Capabilities with { AllowTools = allowTools, AllowedToolIds = ids } };
                Assert.AreEqual(JsonSerializer.Serialize(expected, json), File.ReadAllText(path));
                foreach (var (file, snapshot) in untouched)
                {
                    Assert.AreEqual(snapshot.Time, File.GetLastWriteTimeUtc(file));
                    CollectionAssert.AreEqual(snapshot.Bytes, File.ReadAllBytes(file));
                }
            }
            foreach (var invalid in new[] { original with { Lifecycle = "TaskBound", BoundTaskId = "t" },
                         original with { WorkspaceId = "foreign" }, original with { AgentInstanceId = "other" } })
            {
                var before = JsonSerializer.Serialize(invalid, json);
                File.WriteAllText(path, before);
                await Assert.ThrowsAsync<KeyNotFoundException>(() => service.SetManagementGrantAsync("test", id, true, operatorUserId: "admin"));
                Assert.AreEqual(before, File.ReadAllText(path));
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ManagementGrant_OrdinaryCreationAndEditingCannotAddManagementCapabilities()
    {
        var root = Directory.CreateTempSubdirectory("grant-edit-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var request = new CreateWorkspaceAgentRequest("sample", null, null, null, null, null, null, null, null,
                SelectedCapabilityIds: ["cap-read", "CAP-MANAGE-AGENTS", "cap-manage-tasks"]);
            var agent = await service.CreateAgentAsync("test", request, actorId: "writer");
            CollectionAssert.AreEqual(new[] { "cap-read" }, agent.SelectedCapabilityIds);
            var template = Directory.CreateDirectory(paths.AgentTemplateRoot("pilot"));
            await File.WriteAllTextAsync(Path.Combine(template.FullName, "manifest.json"), """
                {"templateId":"pilot","name":"sample","capabilities":{"allowedToolIds":["cap-read","cap-manage-agents","cap-manage-tasks"]}}
                """);
            var copy = await service.CreateAgentAsync("test", request with
                { Name = "copy", SourceTemplateId = "global:pilot", SelectedCapabilityIds = null }, actorId: "writer");
            CollectionAssert.AreEqual(new[] { "cap-read" }, copy.SelectedCapabilityIds);
            var edit = new UpdateWorkspaceAgentRequest("sample", null, null, null, null, null, null, null, null, true,
                SelectedCapabilityIds: ["cap-write", "cap-manage-agents", "CAP-MANAGE-TASKS"]);
            var edited = await service.UpdateAgentAsync("test", agent.AgentId, edit, actorId: "writer");
            CollectionAssert.AreEqual(new[] { "cap-write" }, edited.SelectedCapabilityIds);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    [DataRow(true,  """{"name":"renamed"}""", true)]
    [DataRow(false, """{"name":"renamed"}""", false)]
    [DataRow(true,  """{"name":"renamed","isEnabled":null}""", true)]
    [DataRow(false, """{"name":"renamed","isEnabled":null}""", false)]
    [DataRow(true,  """{"name":"renamed","isEnabled":false}""", false)]
    [DataRow(false, """{"name":"renamed","isEnabled":true}""", true)]
    public async Task UpdateAgentAsync_ChangesEnabledOnlyWhenExplicitlySet(bool initial, string json, bool expected)
    {
        var root = Directory.CreateTempSubdirectory("agent-enabled-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var agent = await service.CreateAgentAsync("default",
                new("sample", null, null, null, null, null, null, null, null, IsEnabled: initial));
            var request = JsonSerializer.Deserialize<UpdateWorkspaceAgentRequest>(json, JsonSerializerOptions.Web);
            Assert.IsNotNull(request);

            var updated = await service.UpdateAgentAsync("default", agent.AgentId, request);
            var saved = await service.GetAgentAsync("default", agent.AgentId);
            Assert.IsNotNull(saved);
            Assert.AreEqual("renamed", saved.Name);
            Assert.AreEqual(expected, saved.IsEnabled);
            Assert.AreEqual(expected, updated.IsEnabled);
            var entry = await service.FindChatAgentAsync("default", agent.AgentId, default);
            Assert.IsNotNull(entry);
            Assert.AreEqual(expected, entry.Identity.Enabled);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ToolCallingIsScopedToOneAgentAndOmittedUpdatesPreserveIt()
    {
        var root = Directory.CreateTempSubdirectory("ptc-edit-").FullName;
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            Directory.CreateDirectory(Path.Combine(paths.WorkspaceRoot("test"), "Project", "src"));
            Directory.CreateDirectory(Path.Combine(paths.WorkspaceRoot("test"), "Project", "config"));
            var agent = await service.CreateAgentAsync("test",
                new("sample", null, null, null, null, null, null, "deepseek", "flash"));
            Assert.AreEqual("native", agent.ToolCalling!.Mode);
            var basic = new UpdateWorkspaceAgentRequest("sample", null, null, null, null, null, null,
                "deepseek", "flash", true);
            var selection = new AgentToolCalling("hybrid", new()
                { Directories = ["Project/src"], MaxParallelSubCalls = 2, TextSearch = false });
            var change = basic with { ToolCalling = selection };
            var saved = await service.UpdateAgentAsync("test", agent.AgentId, change);
            Assert.AreEqual("hybrid", saved.ToolCalling!.Mode);
            Assert.IsNull(saved.ToolCalling.Workspace);
            await service.UpdateAgentAsync("test", agent.AgentId, basic);
            var detail = await service.GetAgentAsync("test", agent.AgentId);
            Assert.IsNull(detail!.ToolCalling!.Workspace);
            Assert.AreEqual("hybrid", (await service.ListAgentsAsync("test")).Single().ToolCalling!.Mode);
            var noFolders = await service.UpdateAgentAsync("test", agent.AgentId,
                change with { ToolCalling = new("hybrid", null) });
            Assert.AreEqual("hybrid", noFolders.ToolCalling!.Mode);
            Assert.IsNull(noFolders.ToolCalling.Workspace);
            foreach (string[] dirs in new string[][] { [], ["../test"], ["C:/other"], ["Missing"],
                         ["Project", "Project/src"], ["Project/src", "Project/src"], ["Project/config"], [".", "Project"] })
                await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAgentAsync("test", agent.AgentId,
                    change with { ToolCalling = new("ptc", new() { Directories = dirs }) }));
            var whole = await service.UpdateAgentAsync("test", agent.AgentId,
                change with { ToolCalling = new("ptc", new() { Directories = ["."] }) });
            Assert.AreEqual(".", whole.ToolCalling!.Workspace!.Directories.Single());
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAgentAsync("test", agent.AgentId,
                change with { PreferredProviderId = "other", ToolCalling = new("ptc", selection.Workspace) }));
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAgentAsync("test", agent.AgentId,
                change with { ToolCalling = new("invalid") }));
            var disabled = await service.UpdateAgentAsync("test", agent.AgentId, basic with { ToolCalling = new("native") });
            Assert.AreEqual("native", disabled.ToolCalling!.Mode);
            Assert.IsNull(disabled.ToolCalling.Workspace);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task ProjectBasePath_PtcValidatesOnlyRelativeDirectoriesUnderCurrentProject()
    {
        var root = Directory.CreateTempSubdirectory("ptc-project-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(Path.Combine(root.FullName, "data"));
            var project = root.CreateSubdirectory("project").FullName;
            Directory.CreateDirectory(Path.Combine(project, "src", "lib"));
            var cache = new WorkspaceProjectRootCache();
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog, CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance, projectRoots: new WorkspaceProjectRootResolver(paths, cache));
            var agent = await service.CreateAgentAsync("test",
                new("sample", null, null, null, null, null, null, "deepseek", "flash"));
            var change = new UpdateWorkspaceAgentRequest("sample", null, null, null, null, null, null,
                "deepseek", "flash", true) { ToolCalling = new("ptc", new() { Directories = ["src/lib"] }) };
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAgentAsync("test", agent.AgentId, change));
            cache.Set("test", project);
            var saved = await service.UpdateAgentAsync("test", agent.AgentId, change);
            Assert.AreEqual("src/lib", saved.ToolCalling!.Workspace!.Directories.Single());
            Assert.IsFalse(Directory.Exists(Path.Combine(project, "agents")));
            cache.Set("test", null);
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAgentAsync("test", agent.AgentId, change));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task PtcModeIsCopiedOnceFromFileTemplateToAgentProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-ptc-profile", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var directory = Directory.CreateDirectory(paths.AgentTemplateRoot("pilot"));
            var file = Path.Combine(directory.FullName, "manifest.json");
            await File.WriteAllTextAsync(file, """
                {"templateId":"pilot","name":"sample","runtime":{"toolMode":"ptc","ptcWorkspace":{"directories":["src"]}}}
                """);
            var agent = await service.CreateAgentAsync("test", new CreateWorkspaceAgentRequest(
                Name: "sample", Description: null, DisplayName: null, AvatarId: null, AvatarUrl: null,
                SourceTemplateId: "global:pilot", SystemPromptOverride: null, PreferredProviderId: null, PreferredModelId: null));
            await File.WriteAllTextAsync(file, """{"templateId":"pilot","name":"sample"}""");
            var profile = await new PuddingCode.Agents.AgentProfileProvider(paths).LoadAsync(agent.AgentId);
            Assert.AreEqual("ptc", profile.Instance.Runtime?.ToolMode);
            Assert.IsNull(profile.Instance.Runtime?.PtcWorkspace);
            Assert.AreEqual("ptc", profile.Template.Runtime?.ToolMode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ProfileAvatar_ShouldOnlyChangeTheSelectedAgentsAvatar()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-avatar-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var created = await service.CreateAgentAsync("default", new CreateWorkspaceAgentRequest(
                Name: "规划", Description: "拆解任务", DisplayName: null, AvatarId: null, AvatarUrl: null,
                SourceTemplateId: null, SystemPromptOverride: null, PreferredProviderId: "provider",
                PreferredModelId: "my-model", ExplorerModel: "provider/explorer"));
            var id = created.AgentId;
            var avatar = avatars.Catalog.Find("bot-qwen")!;
            var file = Path.Combine(new FileInfo(AvatarCatalogTestFixture.FindJsonSourcePath()).Directory!.Parent!.FullName,
                "default-data", "assets", "agent-avatars", avatar.FileName);
            var upload = await service.SaveCustomAvatarAsync("default", id, await File.ReadAllBytesAsync(file));
            Assert.IsNull(upload.AvatarId);
            var version = upload.AvatarUrl!.Split("?v=").Last();
            var custom = await service.TryResolveCustomAvatarFileAsync("default", id, version, default);
            Assert.IsNotNull(custom);
            Assert.IsNull(await service.TryResolveCustomAvatarFileAsync("default", id, null, default));
            Assert.IsNull(await service.TryResolveCustomAvatarFileAsync("default", id, Guid.NewGuid().ToString("N"), default));
            Assert.IsNull(await service.TryResolveCustomAvatarFileAsync("elsewhere", id, version, default));

            await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() =>
                service.SetPresetAvatarAsync("elsewhere", id, avatar.AvatarId));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                service.SetPresetAvatarAsync("default", id, "missing"));
            Assert.AreEqual(upload.AvatarUrl, (await service.GetAgentAsync("default", id))!.AvatarUrl);

            var selected = await service.SetPresetAvatarAsync("default", id, avatar.AvatarId);
            Assert.AreEqual(avatar.UrlPath, selected.AvatarUrl);
            Assert.IsNull(await service.TryResolveCustomAvatarFileAsync("default", id, version, default));
            Assert.IsFalse(File.Exists(custom.Value.FilePath));
            var reloaded = (await service.ListAgentsAsync("default")).Single();
            Assert.AreEqual(avatar.AvatarId, reloaded.AvatarId);
            Assert.AreEqual(avatar.UrlPath, reloaded.AvatarUrl);
            Assert.AreEqual("my-model", selected.PreferredModelId);
            Assert.AreEqual("provider/explorer", selected.ExplorerModel);
            Assert.AreEqual("拆解任务", selected.Description);
            var reset = await service.DeleteCustomAvatarAsync("default", id);
            Assert.AreEqual(avatars.Catalog.GetDefault().AvatarId, reset.AvatarId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RepeatedTemplateCreationInLongWorkspaceKeepsBothInstances()
    {
        const string workspace = "a-long-workspace-for-two-agents-from-one-template";
        var root = Path.Combine(Path.GetTempPath(), "pudding-create-agents", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatars.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var request = new CreateWorkspaceAgentRequest(Name: "第一位", Description: "规划", DisplayName: null,
                AvatarId: null, AvatarUrl: null, SourceTemplateId: "global:general-assistant",
                SystemPromptOverride: null, PreferredProviderId: null, PreferredModelId: null);
            var first = await service.CreateAgentAsync(workspace, request);
            var second = await service.CreateAgentAsync(workspace, request with { Name = "第二位", Description = "复核" });

            Assert.AreNotEqual(first.AgentId, second.AgentId);
            Assert.AreEqual("规划", (await service.GetAgentAsync(workspace, first.AgentId))!.Description);
            Assert.AreEqual("复核", (await service.GetAgentAsync(workspace, second.AgentId))!.Description);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  \r\n# 中文提示词 🥧\n保留 {{变量}} 与 \\u4e2d  \r\n")]
    public async Task PromptDocuments_ShouldRegisterReferences_AndRoundTripExactContent(string content)
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-prompt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = PuddingDataPaths.FromRoot(root);
            using var avatarFixture = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatarFixture.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(paths, templates, avatarFixture.Catalog,
                CreateMemoryScopeFactory(), NullLogger<WorkspaceAgentFileService>.Instance);
            var created = await service.CreateAgentAsync("default", new CreateWorkspaceAgentRequest(
                Name: "旧名称", Description: null, DisplayName: null, AvatarId: null, AvatarUrl: null,
                SourceTemplateId: null, SystemPromptOverride: null, PreferredProviderId: null, PreferredModelId: null));
            var request = new UpdateWorkspaceAgentRequest(
                Name: "新名称", Description: "中文配置", DisplayName: "新名称", AvatarId: null, AvatarUrl: null,
                SourceTemplateId: null, SystemPromptOverride: null, PreferredProviderId: null, PreferredModelId: null,
                IsEnabled: true, SystemPrompt: content, UserPromptTemplate: content, HeartbeatPrompt: content,
                SoulMdContent: content, AgentsMdContent: content, ToolsMdContent: content,
                BootstrapMdContent: content, MemoryMdContent: content);

            // 先在缺失引用的实例中新增，再覆盖为空/含空白的正文。
            await service.UpdateAgentAsync("default", created.AgentId, request with
            {
                SoulMdContent = "旧人设", AgentsMdContent = "旧协作", ToolsMdContent = "旧工具",
                BootstrapMdContent = "旧引导", MemoryMdContent = "旧记忆", HeartbeatPrompt = "旧心跳",
            });
            var saved = await service.UpdateAgentAsync("default", created.AgentId, request);
            var loaded = await service.GetAgentAsync("default", created.AgentId);
            Assert.IsNotNull(loaded);
            Assert.AreEqual("新名称", loaded.Name);
            Assert.AreEqual("新名称", (await service.ListAgentsAsync("default")).Single().Name);
            foreach (var dto in new[] { saved, loaded })
            {
                foreach (var actual in new[] { dto.SystemPrompt, dto.UserPromptTemplate, dto.HeartbeatPrompt,
                    dto.SoulMdContent, dto.AgentsMdContent, dto.ToolsMdContent, dto.BootstrapMdContent, dto.MemoryMdContent })
                    Assert.AreEqual(content, actual);
            }

            var profile = await new PuddingCode.Agents.AgentProfileProvider(paths).LoadAsync(created.AgentId);
            Assert.AreEqual(content, profile.Template.SystemPrompt);
            foreach (var actual in new[] { profile.Markdown.Soul, profile.Markdown.Agents, profile.Markdown.Tools,
                profile.Markdown.Bootstrap, profile.Markdown.Memory }) Assert.AreEqual(content, actual);
            foreach (var name in new[] { "SOUL.md", "AGENTS.md", "TOOLS.md", "BOOTSTRAP.md", "MEMORY.md", "heartbeatPrompt.md" })
                CollectionAssert.AreEqual(new System.Text.UTF8Encoding(false, true).GetBytes(content),
                    await File.ReadAllBytesAsync(Path.Combine(paths.AgentInstanceRoot(created.AgentId), name)));
            StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(paths.AgentInstanceRoot(created.AgentId), "manifest.json")), "新名称");

            // 未提交文档时保留已有内容和引用。
            await service.UpdateAgentAsync("default", created.AgentId, request with
            {
                SoulMdContent = null, AgentsMdContent = null, ToolsMdContent = null,
                BootstrapMdContent = null, MemoryMdContent = null, HeartbeatPrompt = null,
            });
            Assert.AreEqual(content, (await service.GetAgentAsync("default", created.AgentId))!.SoulMdContent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreateAgentAsync_ShouldBeVisibleInListAgentsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "general-assistant",
                Name: "General Assistant",
                Description: null,
                Role: "Service",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "template-provider",
                PreferredModelId: "template-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10));

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "test01",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: "mimo",
                    PreferredModelId: "mimo-v2.5-pro"));

            var listed = await service.ListAgentsAsync("default");

            Assert.HasCount(1, listed);
            Assert.AreEqual(created.AgentId, listed[0].AgentId);
            Assert.AreEqual("test01", listed[0].Name);
            Assert.AreEqual("mimo", listed[0].PreferredProviderId);
            Assert.AreEqual("mimo-v2.5-pro", listed[0].PreferredModelId);

            var loaded = await service.GetAgentAsync("default", created.AgentId);
            Assert.IsNotNull(loaded);
            Assert.AreEqual("mimo", loaded!.PreferredProviderId);
            Assert.AreEqual("mimo-v2.5-pro", loaded.PreferredModelId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SmartRoleModels_ShouldRoundTripThroughAgentManifest()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pudding-workspace-agent-tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "smart-role-agent",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: "deepseek",
                    PreferredModelId: "deepseek-v4-pro",
                    Role: "Task",
                    SystemPrompt: "instance system prompt",
                    UserPromptTemplate: "Task: {{task}}",
                    MemorySearchMode: "instant",
                    ReasoningEffort: "high",
                    MaxRounds: 88,
                    MaxElapsedSeconds: 900,
                    MaxToolCallsTotal: 77,
                    ContainerImage: "pudding/agent:latest",
                    MemoryLlmProviderId: "deepseek",
                    MemoryLlmModelId: "deepseek-v4-flash",
                    EmbeddingProviderId: "dashscope",
                    EmbeddingModelId: "text-embedding-v4",
                    SelectedCapabilityIds: ["file_read", "file_write"],
                    SkillPackageIds: ["coding"],
                    SoulMdContent: "soul",
                    AgentsMdContent: "agents",
                    ToolsMdContent: "tools",
                    BootstrapMdContent: "bootstrap",
                    MemoryMdContent: "memory",
                    ExplorerModel: " deepseek/deepseek-v4-pro ",
                    ResearcherModel: "deepseek/deepseek-v4-pro",
                    PlannerModel: "deepseek/deepseek-v4-pro",
                    ReviewerModel: "deepseek/deepseek-v4-pro",
                    DeveloperModel: "deepseek/deepseek-v4-pro",
                    DeployerModel: "deepseek/deepseek-v4-pro",
                    TesterModel: "deepseek/deepseek-v4-pro"));

            var listed = (await service.ListAgentsAsync("default")).Single();
            var loaded = await service.GetAgentAsync("default", created.AgentId);

            Assert.AreEqual("deepseek/deepseek-v4-pro", created.ExplorerModel);
            Assert.AreEqual(created.ExplorerModel, listed.ExplorerModel);
            Assert.AreEqual(created.TesterModel, loaded!.TesterModel);
            Assert.AreEqual("Task", loaded.Role);
            Assert.AreEqual("Task: {{task}}", loaded.UserPromptTemplate);
            Assert.AreEqual(77, loaded.MaxToolCallsTotal);
            Assert.AreEqual("pudding/agent:latest", loaded.ContainerImage);
            Assert.AreEqual("dashscope", loaded.EmbeddingProviderId);
            Assert.AreEqual("text-embedding-v4", loaded.EmbeddingModelId);
            CollectionAssert.AreEqual(new[] { "file_read", "file_write" }, loaded.SelectedCapabilityIds);
            CollectionAssert.AreEqual(new[] { "coding" }, loaded.SkillPackageIds);
            Assert.AreEqual("soul", loaded.SoulMdContent);

            var updated = await service.UpdateAgentAsync(
                "default",
                created.AgentId,
                new UpdateWorkspaceAgentRequest(
                    Name: loaded.Name,
                    Description: loaded.Description,
                    DisplayName: loaded.DisplayName,
                    AvatarId: loaded.AvatarId,
                    AvatarUrl: loaded.AvatarUrl,
                    SourceTemplateId: loaded.SourceTemplateId,
                    SystemPromptOverride: loaded.SystemPromptOverride,
                    PreferredProviderId: loaded.PreferredProviderId,
                    PreferredModelId: loaded.PreferredModelId,
                    IsEnabled: loaded.IsEnabled,
                    Role: "Custom",
                    UserPromptTemplate: "Updated: {{task}}",
                    MaxToolCallsTotal: 66,
                    ContainerImage: "pudding/agent:next",
                    MemoryLlmProviderId: "mimo",
                    MemoryLlmModelId: "mimo-v2.5-pro",
                    EmbeddingProviderId: "openai",
                    EmbeddingModelId: "text-embedding-3-small",
                    ExplorerModel: null,
                    ResearcherModel: "mimo/mimo-v2.5-pro",
                    PlannerModel: loaded.PlannerModel,
                    ReviewerModel: loaded.ReviewerModel,
                    DeveloperModel: loaded.DeveloperModel,
                    DeployerModel: loaded.DeployerModel,
                    TesterModel: loaded.TesterModel));

            var reloaded = await service.GetAgentAsync("default", created.AgentId);

            Assert.IsNull(updated.ExplorerModel);
            Assert.AreEqual("mimo/mimo-v2.5-pro", updated.ResearcherModel);
            Assert.AreEqual("Custom", updated.Role);
            Assert.AreEqual("Updated: {{task}}", updated.UserPromptTemplate);
            Assert.AreEqual(66, updated.MaxToolCallsTotal);
            Assert.AreEqual("pudding/agent:next", updated.ContainerImage);
            Assert.AreEqual("openai", updated.EmbeddingProviderId);
            Assert.IsNull(reloaded!.ExplorerModel);
            Assert.AreEqual("mimo/mimo-v2.5-pro", reloaded.ResearcherModel);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GetAndListAgentsAsync_ShouldIgnoreLegacyInstanceLlmConfigAndUseTemplateDefaults()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "general-assistant",
                Name: "General Assistant",
                Description: null,
                Role: "Service",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "deepseek",
                PreferredModelId: "deepseek-v4-pro",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10));

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "default assistant",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:general-assistant",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            Directory.CreateDirectory(paths.AgentInstanceConfigRoot(created.AgentId));
            await File.WriteAllTextAsync(
                paths.AgentInstanceConfigFile(created.AgentId, "llm.json"),
                """
                {
                  "conscious": {
                    "providerId": "legacy-provider",
                    "modelId": "legacy-model"
                  }
                }
                """);

            var loaded = await service.GetAgentAsync("default", created.AgentId);
            var listed = await service.ListAgentsAsync("default");

            Assert.IsNotNull(loaded);
            Assert.AreEqual("deepseek", loaded!.PreferredProviderId);
            Assert.AreEqual("deepseek-v4-pro", loaded.PreferredModelId);
            Assert.HasCount(1, listed);
            Assert.AreEqual("deepseek", listed[0].PreferredProviderId);
            Assert.AreEqual("deepseek-v4-pro", listed[0].PreferredModelId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SetAgentMainSessionAsync_ShouldPersistBindingInAgentManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "main-bound-agent",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            var updated = await service.SetAgentMainSessionAsync("default", created.AgentId, "main-session-123");
            var loaded = await service.GetAgentAsync("default", created.AgentId);
            var listed = await service.ListAgentsAsync("default");

            Assert.AreEqual("main-session-123", updated.MainSessionId);
            Assert.AreEqual("main-session-123", loaded!.MainSessionId);
            Assert.AreEqual("main-session-123", listed.Single().MainSessionId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UpdateReasoningEffortAsync_ShouldPersistOnlyThatField()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "effort-agent",
                    Description: "desc-keep-me",
                    DisplayName: "Effort Agent",
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: "prompt-keep-me",
                    PreferredProviderId: null,
                    PreferredModelId: null));

            var before = await service.GetAgentAsync("default", created.AgentId);
            Assert.IsNull(before!.ReasoningEffort, "新建 Agent 不应自带显式档位");

            var updated = await service.UpdateReasoningEffortAsync("default", created.AgentId, "MAX");
            Assert.AreEqual("max", updated.ReasoningEffort);

            // 落盘真源：直接读 manifest.json，不采信返回值。
            var manifestPath = Path.Combine(paths.AgentInstanceRoot(created.AgentId), "manifest.json");
            var persisted = JsonSerializer.Deserialize<AgentInstanceManifest>(
                await File.ReadAllTextAsync(manifestPath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.AreEqual("max", persisted!.ReasoningEffort);

            // 读回与列表都必须反映新值，否则前端切 Agent 后仍显示旧档位。
            var loaded = await service.GetAgentAsync("default", created.AgentId);
            Assert.AreEqual("max", loaded!.ReasoningEffort);
            Assert.AreEqual("max", (await service.ListAgentsAsync("default")).Single().ReasoningEffort);

            // 只改一个字段：除思考强度外，其它字段必须与更新前逐项相同。
            // （不断言具体字面量：创建路径对 SystemPromptOverride 的落盘规则不属于本用例范围）
            Assert.AreEqual(before.DisplayName, updated.DisplayName);
            Assert.AreEqual(before.SystemPrompt, updated.SystemPrompt);
            Assert.AreEqual(before.Description, updated.Description);
            Assert.AreEqual(before.PreferredProviderId, updated.PreferredProviderId);
            Assert.AreEqual(before.PreferredModelId, updated.PreferredModelId);
            Assert.AreEqual(before.IsEnabled, updated.IsEnabled);

            // 管理端兼容镜像同步；不同步会让管理端显示旧值（第二真源）。
            var mirrorPath = paths.AgentInstanceConfigFile(created.AgentId, "llm.json");
            var mirror = JsonSerializer.Deserialize<AgentInstanceLlmConfig>(
                await File.ReadAllTextAsync(mirrorPath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.AreEqual("max", mirror!.Conscious!.ReasoningEffort);

            // auto = 清除显式配置，回到模型默认。
            var cleared = await service.UpdateReasoningEffortAsync("default", created.AgentId, "auto");
            Assert.IsNull(cleared.ReasoningEffort);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UpdateReasoningEffortAsync_ShouldRejectUnsupportedLevelWithoutWriting()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "effort-reject-agent",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            var manifestPath = Path.Combine(paths.AgentInstanceRoot(created.AgentId), "manifest.json");

            await Assert.ThrowsAsync<ArgumentException>(
                () => service.UpdateReasoningEffortAsync("default", created.AgentId, "medium"));

            // 拒绝必须是「什么都没写」：静默回落或半写都会让用户误以为改了档位。
            Assert.IsFalse((await File.ReadAllTextAsync(manifestPath)).Contains("medium", StringComparison.Ordinal));
            Assert.IsNull((await service.GetAgentAsync("default", created.AgentId))!.ReasoningEffort);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreateAgentAsync_ShouldEnsureDefaultMemoryLibrary()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var memoryAdmin = new RecordingMemoryLibraryAdminService();
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(memoryAdmin),
                NullLogger<WorkspaceAgentFileService>.Instance);

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "test01",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            Assert.HasCount(1, memoryAdmin.EnsureDefaultCalls);
            Assert.AreEqual("default", memoryAdmin.EnsureDefaultCalls[0].WorkspaceId);
            Assert.AreEqual(created.AgentId, memoryAdmin.EnsureDefaultCalls[0].AgentId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreateAgentAsync_ShouldResolveAvatarFromGlobalTemplatePrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "zixun",
                Name: "咨询专家",
                Description: null,
                Role: "Service",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: null,
                PreferredModelId: null,
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10,
                AvatarId: "smile"));

            var created = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "咨询专家",
                    Description: null,
                    DisplayName: "咨询专家",
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:zixun",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            var listed = await service.ListAgentsAsync("default");

            Assert.AreEqual("smile", created.AvatarId);
            Assert.AreEqual("/assets/agent-avatars/agent-avatar-smile.png", created.AvatarUrl);
            Assert.HasCount(1, listed);
            Assert.AreEqual("smile", listed[0].AvatarId);
            Assert.AreEqual("/assets/agent-avatars/agent-avatar-smile.png", listed[0].AvatarUrl);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task FindFirstEnabledAuditAgentAsync_ShouldReturn_Audit_Agent_Profile_From_Template()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "aaa-service",
                Name: "Service Agent",
                Description: null,
                Role: "Service",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "service-provider",
                PreferredModelId: "service-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10,
                ConsciousProfileId: "service.default"));
            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "zzz-audit",
                Name: "Audit Agent",
                Description: null,
                Role: "Audit",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "audit-provider",
                PreferredModelId: "audit-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 20,
                ConsciousProfileId: "audit.default"));

            await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "service",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:aaa-service",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));
            var audit = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "audit",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:zzz-audit",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            var profile = await service.FindFirstEnabledAuditAgentAsync("default");

            Assert.IsNotNull(profile);
            Assert.AreEqual("default", profile!.WorkspaceId);
            Assert.AreEqual(audit.AgentId, profile.AgentInstanceId);
            Assert.AreEqual("global:zzz-audit", profile.AgentTemplateId);
            Assert.AreEqual("audit.default", profile.ProfileId);
            Assert.AreEqual("audit-provider", profile.ProviderId);
            Assert.AreEqual("audit-model", profile.ModelId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreateAgentAsync_ShouldReject_Second_Audit_Agent_In_Workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "audit-one",
                Name: "Audit One",
                Description: null,
                Role: "Audit",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "audit-provider",
                PreferredModelId: "audit-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10));
            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "audit-two",
                Name: "Audit Two",
                Description: null,
                Role: "Audit",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "audit-provider",
                PreferredModelId: "audit-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 20));

            var first = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "audit one",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:audit-one",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            try
            {
                await service.CreateAgentAsync(
                    "default",
                    new CreateWorkspaceAgentRequest(
                        Name: "audit two",
                        Description: null,
                        DisplayName: null,
                        AvatarId: null,
                        AvatarUrl: null,
                        SourceTemplateId: "global:audit-two",
                        SystemPromptOverride: null,
                        PreferredProviderId: null,
                        PreferredModelId: null));
                Assert.Fail("Expected WorkspaceAuditAgentConflictException.");
            }
            catch (WorkspaceAuditAgentConflictException ex)
            {
                StringAssert.Contains(ex.Message, "当前工作空间已存在审计类型的agent");
                Assert.AreEqual(first.AgentId, ex.ExistingAgentId);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UpdateAgentAsync_ShouldReject_Changing_Another_Agent_To_Audit_When_Workspace_Has_Audit()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-workspace-agent-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var paths = PuddingDataPaths.FromRoot(root);
            var dbPath = Path.Combine(root, "platform.db");
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using (var db = new PlatformDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            using var avatarFixture = new AvatarCatalogTestFixture();
            var avatarCatalog = avatarFixture.Catalog;
            var templateService = new AgentTemplateFileService(
                paths,
                avatarCatalog,
                NullLogger<AgentTemplateFileService>.Instance);
            var service = new WorkspaceAgentFileService(
                paths,
                templateService,
                avatarCatalog,
                CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance);

            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "service-one",
                Name: "Service One",
                Description: null,
                Role: "Service",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: null,
                PreferredModelId: null,
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 10));
            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "audit-one",
                Name: "Audit One",
                Description: null,
                Role: "Audit",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "audit-provider",
                PreferredModelId: "audit-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 20));
            await templateService.CreateTemplateAsync(new UpsertGlobalAgentTemplateRequest(
                TemplateId: "audit-two",
                Name: "Audit Two",
                Description: null,
                Role: "Audit",
                SystemPrompt: null,
                UserPromptTemplate: null,
                PreferredProviderId: "audit-provider",
                PreferredModelId: "audit-model",
                MaxContextTokens: 8192,
                ContainerImage: null,
                SelectedCapabilityIds: [],
                SelectedSkillPackageIds: [],
                IsEnabled: true,
                SortOrder: 30));

            var audit = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "audit one",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:audit-one",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));
            var serviceAgent = await service.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest(
                    Name: "service one",
                    Description: null,
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: "global:service-one",
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null));

            try
            {
                await service.UpdateAgentAsync(
                    "default",
                    serviceAgent.AgentId,
                    new UpdateWorkspaceAgentRequest(
                        Name: "service one",
                        Description: null,
                        DisplayName: null,
                        AvatarId: null,
                        AvatarUrl: null,
                        SourceTemplateId: "global:audit-two",
                        SystemPromptOverride: null,
                        PreferredProviderId: null,
                        PreferredModelId: null,
                        IsEnabled: true));
                Assert.Fail("Expected WorkspaceAuditAgentConflictException.");
            }
            catch (WorkspaceAuditAgentConflictException ex)
            {
                StringAssert.Contains(ex.Message, "当前工作空间已存在审计类型的agent");
                Assert.AreEqual(audit.AgentId, ex.ExistingAgentId);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FolderFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("agent-folders-");
        private readonly AvatarCatalogTestFixture _avatars = new();
        public PlatformDbContextFactory Database => new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root.FullName, "platform.db")};Pooling=False;Foreign Keys=True")
            .Options);

        public WorkspaceAgentFileService Open()
        {
            using var db = Database.CreateDbContext();
            db.Database.EnsureCreated();
            var paths = PuddingDataPaths.FromRoot(_root.FullName);
            var templates = new AgentTemplateFileService(paths, _avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            return new(paths, templates, _avatars.Catalog, CreateMemoryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance, folderDatabase: Database);
        }

        public void Dispose()
        {
            _avatars.Dispose();
            _root.Delete(true);
        }
    }

    [TestMethod]
    public async Task Folders_CrudSortAndMoveSurviveReopen()
    {
        using var fixture = new FolderFixture();
        var service = fixture.Open();
        var a = await service.SaveFolderAsync("default", null, "A", null, 2, default);
        var b = await service.SaveFolderAsync("default", null, "B", a.Id, 1, default);
        await service.SaveFolderAsync("default", b.Id, "  renamed  ", null, 0, default);
        service = fixture.Open();
        var folders = await service.ListFoldersAsync("default", default);
        CollectionAssert.AreEqual(new[] { "renamed", "A" }, folders.Select(f => f.Name).ToArray());
        Assert.IsNull(folders.First().ParentId);
        await service.DeleteFolderAsync("default", a.Id, default);
        Assert.AreEqual(b.Id, (await service.ListFoldersAsync("default", default)).Single().Id);
    }

    [TestMethod]
    public async Task Folders_RejectCyclesAndDeletingParentWithoutChangingTree()
    {
        using var fixture = new FolderFixture();
        var service = fixture.Open();
        var a = await service.SaveFolderAsync("default", null, "A", null, 0, default);
        var b = await service.SaveFolderAsync("default", null, "B", a.Id, 0, default);
        var c = await service.SaveFolderAsync("default", null, "C", b.Id, 0, default);
        foreach (var parent in new[] { a.Id, b.Id, c.Id })
            await Assert.ThrowsAsync<AgentFolderConflictException>(() =>
                service.SaveFolderAsync("default", a.Id, "edited", parent, 0, default));
        await Assert.ThrowsAsync<AgentFolderConflictException>(() => service.DeleteFolderAsync("default", a.Id, default));
        var root = (await service.ListFoldersAsync("default", default)).Single(f => f.ParentId == null);
        Assert.AreEqual("A", root.Name);
    }

    [TestMethod]
    public async Task Folders_ValidateNamesWorkspaceAndResidentIdentity()
    {
        using var fixture = new FolderFixture();
        var service = fixture.Open();
        var a = await service.SaveFolderAsync("default", null, "A", null, 0, default);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveFolderAsync("default", null, "  ", null, 0, default));
        await Assert.ThrowsAsync<AgentFolderConflictException>(() => service.SaveFolderAsync("default", null, "a", null, 0, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.SaveFolderAsync("other", null, "B", a.Id, 0, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DeleteFolderAsync("other", a.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.MoveAgentAsync("default", "missing", a.Id, default));
        Assert.IsEmpty(await service.ListFoldersAsync("other", default));
    }

    [TestMethod]
    public async Task Folders_AgentMovesPersistAndDeletingAgentReleasesFolder()
    {
        using var fixture = new FolderFixture();
        var service = fixture.Open();
        var folder = await service.SaveFolderAsync("default", null, "A", null, 0, default);
        var agent = await service.CreateAgentAsync("default", new("test", null, null, null, null, null, null, null, null));
        var id = agent.AgentId;
        await service.MoveAgentAsync("default", id, folder.Id, default);
        service = fixture.Open();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.MoveAgentAsync("default", id, "unknown", default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.MoveAgentAsync("other", id, null, default));
        Assert.AreEqual(folder.Id, (await service.ListAgentsAsync("default")).Single().FolderId);
        Assert.AreEqual(folder.Id, (await service.GetAgentAsync("default", id))!.FolderId);
        var edited = await service.UpdateAgentAsync("default", id,
            new("renamed", null, null, null, null, null, null, null, null, true));
        Assert.AreEqual(folder.Id, edited.FolderId);
        await Assert.ThrowsAsync<AgentFolderConflictException>(() => service.DeleteFolderAsync("default", folder.Id, default));
        await service.MoveAgentAsync("default", id, null, default);
        Assert.IsNull((await service.GetAgentAsync("default", id))!.FolderId);
        await service.MoveAgentAsync("default", id, folder.Id, default);
        await service.DeleteAgentAsync("default", id);
        await service.DeleteFolderAsync("default", folder.Id, default);
        Assert.IsEmpty(await service.ListFoldersAsync("default", default));
    }

    [TestMethod]
    public async Task Folders_ExistingDatabaseBootstrapsTwiceWithoutLosingData()
    {
        using var fixture = new FolderFixture();
        var service = fixture.Open();
        using var db = fixture.Database.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AgentFolderMembers; DROP TABLE AgentFolders;");
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(db);
        var root = await service.SaveFolderAsync("default", null, "A", null, 0, default);
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(db);
        Assert.AreEqual(root.Id, (await service.ListFoldersAsync("default", default)).Single().Id);
    }

    private static IServiceScopeFactory CreateMemoryScopeFactory(
        IMemoryLibraryAdminService? memoryAdmin = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(memoryAdmin ?? new RecordingMemoryLibraryAdminService());
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class RecordingMemoryLibraryAdminService : IMemoryLibraryAdminService
    {
        public List<(string WorkspaceId, string AgentId)> EnsureDefaultCalls { get; } = [];

        public Task<MemoryLibraryOverviewDto> GetOverviewAsync(string workspaceId, string agentId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryRecord>> GetLibrariesAsync(string workspaceId, string agentId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<LibraryRecord> EnsureDefaultLibraryAsync(string workspaceId, string agentId, CancellationToken ct = default)
        {
            EnsureDefaultCalls.Add((workspaceId, agentId));
            return Task.FromResult(new LibraryRecord(
                LibraryId: $"library-{EnsureDefaultCalls.Count}",
                WorkspaceId: workspaceId,
                Name: "默认记忆图书馆",
                Description: "Agent 专属记忆图书馆",
                CreatedAt: 1,
                UpdatedAt: 1,
                AgentId: agentId));
        }

        public Task<IReadOnlyList<MemoryLibraryTreeNodeDto>> GetTreeAsync(string workspaceId, string agentId, string libraryId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryBookPageDto> GetBookPageAsync(string workspaceId, string agentId, string bookId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<MemorySearchResultDto>> SearchAsync(string workspaceId, string agentId, string query, int topK, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<SourceReferenceRecord>> GetSourcesAsync(string workspaceId, string agentId, string ownerType, string ownerId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryPointersDto> GetPointersAsync(string workspaceId, string agentId, string sourceType, string sourceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryLibraryTreeNodeDto> CreateTreeNodeAsync(string workspaceId, string agentId, CreateMemoryTreeNodeRequest req, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryBookPageDto> CreateBookAsync(string workspaceId, string agentId, CreateMemoryBookRequest req, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryBookPageDto> UpdateBookAsync(string workspaceId, string agentId, string bookId, UpdateMemoryBookRequest req, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryChapterSectionDto> CreateChapterAsync(string workspaceId, string agentId, CreateMemoryChapterRequest req, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MemoryChapterSectionDto> UpdateChapterAsync(string workspaceId, string agentId, string chapterId, UpdateMemoryChapterRequest req, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> ArchiveBookAsync(string workspaceId, string agentId, string bookId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> ArchiveChapterAsync(string workspaceId, string agentId, string chapterId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
