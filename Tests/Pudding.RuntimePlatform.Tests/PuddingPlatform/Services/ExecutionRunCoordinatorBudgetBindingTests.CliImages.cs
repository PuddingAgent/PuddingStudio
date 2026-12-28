using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;

namespace PuddingPlatformTests.Services;

public sealed partial class ExecutionRunCoordinatorBudgetBindingTests
{
    private const string ImageId = "vision-1234567890abcdef1234567890abcdef";
    private static readonly ContentPart ImagePart = new() { Type = "image", ArtifactId = ImageId };

    [TestMethod]
    [DataRow("codex", true)]
    [DataRow("antigravity", true)]
    [DataRow("dsh", false)]
    [DataRow("unknown", false)]
    [DataRow(null, true)]
    public void WorkspaceAgentsExposeActualImageSupport(string? driver, bool expected)
    {
        var models = new Mock<ILlmConfigService>();
        models.Setup(m => m.GetAllModels()).Returns([
            new LlmModelInfo { ProviderId = "p", ModelId = "photo", CapabilityTags = ["Vision"] },
            new LlmModelInfo { ProviderId = "p", ModelId = "text", CapabilityTags = ["text"] }
        ]);
        var controller = new WorkspaceAgentApiController(null!, null!, null!, models: models.Object);
        var agent = new WorkspaceAgentDto("a", "agent", null, null, null, null, null, null, null,
            "p", "photo", true, false, default, default, CliInstallationId: driver == null ? null : "local");
        var actual = controller.WithSource(agent, driver == null ? [] : [new("local", "tool", driver, [])]);
        Assert.AreEqual(expected, JsonSerializer.SerializeToElement(actual, JsonSerializerOptions.Web)
            .GetProperty("supportsImageInput").GetBoolean());
        Assert.IsFalse(controller.WithSource(agent with { PreferredModelId = "text" }, []).SupportsImageInput);
        Assert.IsFalse(controller.WithSource(agent with { PreferredProviderId = "other" }, []).SupportsImageInput);
    }

    private sealed class CliBindings(string driver) : IRuntimeBridgeBindingResolver
    {
        public RuntimeBridgeProviderBinding Resolve(string workspaceId, string agentId, string? actorId) =>
            new("cli:" + driver, "revision");
    }

    [TestMethod]
    [DataRow("content", true)]
    [DataRow("empty-text", true)]
    [DataRow("ids", true)]
    [DataRow("parts", false)]
    [DataRow("metadata", false)]
    public async Task DshRefusesImagesBeforeEnqueue(string shape, bool preflight)
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        using var scope = host.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var bindings = new CliBindings("dsh");
        var handler = BuildImageHandler(db, bindings, !preflight);
        var api = ImageController(preflight ? bindings : null);
        var request = new SubmitTurnHttpRequest
        {
            ClientRequestId = "request", ClientMessageId = "input",
            Recipients = new RecipientRequest { Type = "agent", AgentIds = ["agent-1"] },
            Content = shape is "content" or "empty-text"
                ? [new ContentPart { Type = "text", Text = shape == "content" ? "read" : "" }, ImagePart] : [],
            VisualArtifactIds = shape == "ids" ? [ImageId] : null,
            ContentParts = shape == "parts" ? [ImagePart] : null,
            Metadata = shape == "metadata" ? new Dictionary<string, string> { ["vision_artifact_id"] = ImageId } : null
        };
        var response = await api.SubmitTurn("conv-1", request, "ws-1", handler, default);
        var bad = Assert.IsInstanceOfType<BadRequestObjectResult>(response);
        Assert.AreEqual(400, bad.StatusCode);
        var json = JsonSerializer.SerializeToElement(bad.Value);
        Assert.AreEqual("cli_image_input_unsupported", json.GetProperty("code").GetString());
        Assert.AreEqual("dsh", json.GetProperty("driver").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("message").GetString()));
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync());
        Assert.IsFalse(await db.ChatMessages.AnyAsync());
        Assert.IsFalse(await db.AcceptanceBatches.AnyAsync());
        Assert.IsFalse(await db.ConversationEvents.AnyAsync());
        Assert.IsFalse(db.ChangeTracker.HasChanges());
    }

    private static ConversationTurnsController ImageController(CliBindings? bindings)
    {
        var catalog = new Mock<IWorkspaceAgentCatalog>();
        catalog.Setup(c => c.ListAgentsAsync("ws-1", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var access = new ScopedChatAccess(null!, null!, catalog.Object);
        return new ConversationTurnsController(access, null!, bindings: bindings)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "actor-1")], "test"))
            } }
        };
    }

    private static SubmitTurnHandler BuildImageHandler(PlatformDbContext db, CliBindings bindings, bool mayRead)
    {
        var files = new Mock<IVisualArtifactLocalFileResolver>(MockBehavior.Strict);
        if (mayRead) files.Setup(f => f.ResolveLocalFileAsync("ws-1", ImageId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VisualArtifactLocalFile(ImageId, "server-only", "image/png", 1, 1, null));
        return new SubmitTurnHandler(new ConversationAcceptanceStore(db, new CommittedEventSignal(),
            NullLogger<ConversationAcceptanceStore>.Instance, runtimeBindings: bindings),
            files.Object, NullLogger<SubmitTurnHandler>.Instance);
    }

    [TestMethod]
    public void EmptyTextWithoutAnImageStillFailsValidation()
    {
        var request = new SubmitTurnHttpRequest
        {
            ClientRequestId = "request", ClientMessageId = "input",
            Recipients = new RecipientRequest { Type = "agent", AgentIds = ["agent-1"] },
            Content = [new ContentPart { Type = "text", Text = "  " }]
        };
        Assert.IsNotNull(ConversationContentValidator.Validate(request.NormalizeImages().Content));
    }

    [TestMethod]
    [DataRow("codex", null)]
    [DataRow("antigravity", null)]
    [DataRow("codex", "")]
    [DataRow("antigravity", "  ")]
    public async Task ImageOnlyTurnSurvivesSqliteAndTextOnlySnapshot(string driver, string? placeholder)
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        using var scope = host.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var bindings = new CliBindings(driver);
        var request = new SubmitTurnHttpRequest
        {
            ClientRequestId = "request", ClientMessageId = "input",
            Recipients = new RecipientRequest { Type = "agent", AgentIds = ["agent-1"] },
            Content = placeholder == null ? [ImagePart] : [new ContentPart { Type = "text", Text = placeholder }],
            VisualArtifactIds = [ImageId]
        };
        var response = await ImageController(bindings).SubmitTurn("conv-1", request, "ws-1",
            BuildImageHandler(db, bindings, true), default);
        var accepted = Assert.IsInstanceOfType<AcceptanceResult>(Assert.IsInstanceOfType<AcceptedResult>(response).Value);
        var scopes = host.Provider.GetRequiredService<IServiceScopeFactory>();
        var leases = new SqliteExecutionLeaseStore(scopes, NullLogger<SqliteExecutionLeaseStore>.Instance);
        var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        Assert.AreEqual(accepted.CommandIds.Single(), lease.CommandId);
        var capture = new CapturingExecutor();
        var coordinator = new ExecutionRunCoordinator(leases, new FakeJournal(), capture,
            new FakeProfileResolver(), new FakeSnapshotFactory(),
            new ChatMessageRepository(host.Provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>()),
            scope.ServiceProvider.GetRequiredService<IExecutionCommandReader>(), new FakeInbox(),
            new FakeAudioResolver(), new FakeLlmConfigService(), NullLogger<ExecutionRunCoordinator>.Instance);
        var outcome = await coordinator.ExecuteAsync(lease, default);
        Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
        var context = capture.LastContext;
        Assert.IsNotNull(context);
        Assert.AreEqual(driver, context.ExecutionProvider.CliDriver);
        Assert.AreEqual("", context.MessageText);
        Assert.AreEqual(ImageId, context.VisualArtifactIds!.Single());
        Assert.AreEqual(ImageId, context.ContentParts!.OfType<LlmImagePart>().Single().ArtifactId);
        Assert.DoesNotContain("server-only", (await db.ConversationEvents.SingleAsync()).Payload);
    }
}
