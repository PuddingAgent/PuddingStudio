using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

public abstract class ManageTasksToolTestBase
{
    protected const string AgentId = "agent-1";
    protected const string SessionId = "session-1";
    protected abstract string WorkspaceId { get; }
    private PlatformTestDatabase _database = null!;
    protected PlatformDbContextFactory Factory => _database.Factory;
    protected ManageTasksTool Manage { get; private set; } = null!;

    [TestInitialize]
    public async Task InitializeToolAsync()
    {
        _database = new PlatformTestDatabase(GetType().Name);
        await _database.InitializeAsync(async db =>
        {
            await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
            await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        });

        Manage = new ManageTasksTool(
            new WorkspaceTaskAdminService(Factory),
            Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance,
            new PuddingRuntimeTests.Tools.TestTaskGrant(),
            new TaskDiscussionService(Factory));
    }

    [TestCleanup]
    public void CleanupTool() => _database?.Dispose();

    protected ToolExecutionContext Context() => new()
    {
        WorkspaceId = WorkspaceId,
        SessionId = SessionId,
        AgentInstanceId = AgentId,
    };

    private ToolExecutionRequest Request(Dictionary<string, object?> args) => new()
    {
        ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
        ArgumentsJson = JsonSerializer.Serialize(args),
        Context = Context(),
    };

    protected async Task<JsonElement> RunOkAsync(Dictionary<string, object?> args)
    {
        var result = await Manage.ExecuteAsync(Request(args));
        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(result.Output);
        using var document = JsonDocument.Parse(result.Output);
        return document.RootElement.Clone();
    }

    protected async Task<string> RunFailAsync(Dictionary<string, object?> args)
    {
        var result = await Manage.ExecuteAsync(Request(args));
        Assert.IsFalse(result.Success, "期望失败但执行成功。");
        Assert.IsNotNull(result.Error);
        return result.Error;
    }
}
