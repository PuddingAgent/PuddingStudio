using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// manage_tasks 的 task_type 参数面测试（ADR-092 决策 2 / 看板卡 ef7d6378）：
/// create/update 透传任务类型；缺省不传时行为不变（null → "general"，存储层兜底）。
/// 真实 ManageTasksTool → WorkspaceTaskAdminService → SQLite。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolTaskTypeTests
{
    private const string WorkspaceId = "ws-manage-tasktype";
    private const string AgentId = "agent-1";
    private const string SessionId = "session-1";

    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private ManageTasksTool _manage = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-manage-tasktype", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
            await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        }

        _manage = new ManageTasksTool(
            new WorkspaceTaskAdminService(_factory),
            Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, new PuddingRuntimeTests.Tools.TestTaskGrant(), new TaskDiscussionService(_factory));
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // create 传 task_type：透传落库，读回等于所传值（归一为小写），而非 general
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Create_WithTaskType_PersistsValueInsteadOfGeneral()
    {
        var output = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "编码卡",
            ["task_type"] = " Coding ",
        });

        Assert.AreEqual("coding", output.GetProperty("task").GetProperty("task_type").GetString());

        var readBack = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "get",
            ["task_id"] = output.GetProperty("task").GetProperty("task_id").GetString(),
        });
        Assert.AreEqual("coding", readBack.GetProperty("task").GetProperty("task_type").GetString());
    }

    // ─────────────────────────────────────────────────────────────
    // create 不传 task_type：行为与既有完全一致（null → "general"）
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Create_WithoutTaskType_KeepsGeneralDefault()
    {
        var output = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "默认类型卡",
        });

        Assert.AreEqual("general", output.GetProperty("task").GetProperty("task_type").GetString());
    }

    // ─────────────────────────────────────────────────────────────
    // update 传 task_type：改写既有卡类型（复用 PatchAsync(taskType) 管道）
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Update_WithTaskType_RewritesType()
    {
        var taskId = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "待改类型卡",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["task_type"] = "Research",
        });

        var readBack = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "get",
            ["task_id"] = taskId,
        });
        Assert.AreEqual("research", readBack.GetProperty("task").GetProperty("task_type").GetString());
    }

    // ─────────────────────────────────────────────────────────────
    // 帮助
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task TaskDiscussion_IdentityReplyFileAndWorkspaceBoundary()
    {
        var id = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "费用问题" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;
        var service = new TaskDiscussionService(_factory);
        var first = await service.WriteAsync(WorkspaceId, id, PuddingPlatform.Data.Entities.TaskCommentAuthorKind.User,
            "owner", new TaskPostDraft("请核对", Mention: AgentId), default);
        var reply = await RunOkAsync(new()
        {
            ["action"] = "comment", ["task_id"] = id, ["content"] = "复核完成", ["reply_to"] = first.CommentId,
            ["document_name"] = "复核.md", ["deliverable"] = true, ["agent_id"] = "somebody-else",
        });
        Assert.AreEqual(AgentId, reply.GetProperty("author_id").GetString());
        var posts = (await RunOkAsync(new() { ["action"] = "comments", ["task_id"] = id })).GetProperty("items");
        Assert.AreEqual(2, posts.GetArrayLength());
        Assert.AreEqual(first.CommentId, posts[1].GetProperty("reply_to").GetString());
        Assert.IsTrue(posts[1].GetProperty("deliverable").GetBoolean());
        var file = await service.FileAsync(WorkspaceId, id, reply.GetProperty("comment_id").GetString()!, default);
        Assert.AreEqual("复核完成", System.Text.Encoding.UTF8.GetString(file!.Value.Bytes));
        await Assert.ThrowsAsync<TaskStoreException>(() => service.ReadAsync("other", id, null, default));
        var otherId = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "其他" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;
        Assert.IsNull(await service.FileAsync(WorkspaceId, otherId, reply.GetProperty("comment_id").GetString()!, default));
        await Assert.ThrowsAsync<TaskStoreException>(() => service.PostAsAgentAsync(WorkspaceId, otherId, AgentId,
            new TaskPostDraft("不能跨任务引用", first.CommentId), default));
        var store = new SqliteWorkspaceTaskStore(_factory);
        Assert.IsFalse(await store.HardDeleteTaskAsync(WorkspaceId, id));
        var t = (await store.GetTaskAsync(WorkspaceId, id))!;
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, t.Status);
        Assert.IsFalse(t.AutoDispatchEnabled);
        Assert.IsNull(t.ActiveAssignmentId);
        var commands = new TaskCommandService(store, _factory);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            commands.ConcludeAsync(WorkspaceId, id, t.Version, "owner", true, default));
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await store.GetTaskAsync(WorkspaceId, id))!.Status);
        Assert.AreEqual(2, (await service.ReadAsync(WorkspaceId, id, null, default)).Items.Count);
    }

    [TestMethod]
    public async Task TaskDiscussion_InviteLimitsReadsAndOneReplyToTheCurrentRecipient()
    {
        var id = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "公开讨论" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;
        var service = new TaskDiscussionService(_factory);
        var invite = await service.WriteAsync(WorkspaceId, id, PuddingPlatform.Data.Entities.TaskCommentAuthorKind.User,
            "owner", new TaskPostDraft("请核对", Mention: AgentId), default);
        for (var i = 0; i < 4; ++i)
            await service.PostAsAgentAsync(WorkspaceId, id, "other", new TaskPostDraft($"留言{i}"), default);
        Task<TaskPostPage> Read(long? before = null) =>
            service.ReadInvitedAsync(WorkspaceId, id, "owner", AgentId, invite.CommentId, before, default);
        var page = await Read();
        Assert.IsNotNull(page.Before);
        Assert.AreEqual(invite.CommentId, (await Read(page.Before)).Items.Single().CommentId);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            service.ReadInvitedAsync(WorkspaceId, id, "other", AgentId, invite.CommentId, null, default));
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            service.ReadInvitedAsync("other", id, "owner", AgentId, invite.CommentId, null, default));
        Task<TaskPost> Reply() => service.PostInvitedReplyAsync(WorkspaceId, id, "owner", AgentId,
            invite.CommentId, "已核对", default);
        var post = await Reply();
        Assert.AreEqual(post.CommentId, (await Reply()).CommentId);
        await using var db = await _factory.CreateDbContextAsync();
        await db.TaskPostDetails.Where(d => d.CommentId == invite.CommentId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Mention, "other"));
        await Assert.ThrowsAsync<TaskStoreException>(() => Read());
        await Assert.ThrowsAsync<TaskStoreException>(() => Reply());
    }

    [TestMethod]
    public async Task TaskDiscussion_PagingAndNoRecursiveMention()
    {
        var id = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "分页" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;
        var service = new TaskDiscussionService(_factory);
        for (int i = 0; i < 51; i++)
            await service.PostAsAgentAsync(WorkspaceId, id, AgentId, new TaskPostDraft($"@其他 {i}", Mention: "other"), default);
        var newest = await service.ReadAsync(WorkspaceId, id, null, default);
        Assert.AreEqual(50, newest.Items.Count);
        Assert.IsTrue(newest.Items.All(p => p.Mention == null));
        var earliest = await service.ReadAsync(WorkspaceId, id, newest.Before, default);
        Assert.AreEqual("@其他 0", earliest.Items.Single().Content);
        Assert.IsNull(earliest.Before);
        await Assert.ThrowsAsync<TaskStoreException>(() => service.PostAsAgentAsync(WorkspaceId, id, AgentId,
            new TaskPostDraft("附件", FileName: "../test", File: [1]), default));
    }

    [TestMethod]
    public async Task ManageTasks_UpdateRejectedAndSubmitVerificationQueued()
    {
        var created = await RunOkAsync(new()
        {
            ["action"] = "create", ["title"] = "交付", ["acceptance_criteria"] = "报告完整"
        });
        var id = created.GetProperty("task").GetProperty("task_id").GetString()!;
        var ready = await RunOkAsync(new() { ["action"] = "update", ["task_id"] = id, ["status"] = "Ready" });
        Assert.IsTrue(ready.GetProperty("can_submit_verification").GetBoolean());
        var version = ready.GetProperty("task").GetProperty("version").GetInt32();
        var denied = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "completion", Context = Context(),
            ArgumentsJson = JsonSerializer.Serialize(new { action = "update", task_id = id, status = "Completed" })
        });
        Assert.IsFalse(denied.Success);
        StringAssert.Contains(denied.Error!, "completion_requires_gate");
        StringAssert.Contains(denied.Error!, "409");
        var post = await RunOkAsync(new()
        {
            ["action"] = "comment", ["task_id"] = id, ["content"] = "报告", ["deliverable"] = true
        });
        var request = new Dictionary<string, object?>
        {
            ["action"] = "submit_verification", ["task_id"] = id, ["expected_version"] = version,
            ["deliverable_id"] = post.GetProperty("comment_id").GetString()
        };
        var accepted = await RunOkAsync(request);
        Assert.AreEqual(202, accepted.GetProperty("status_code").GetInt32());
        var runId = accepted.GetProperty("gate_run_id").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(runId));
        Assert.AreEqual(runId, (await RunOkAsync(request)).GetProperty("gate_run_id").GetString());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await db.WorkspaceTasks.SingleAsync()).Status);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    private async Task<JsonElement> RunOkAsync(Dictionary<string, object?> args)
    {
        var result = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = JsonSerializer.Serialize(args),
            Context = Context(),
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(result.Output);
        return JsonDocument.Parse(result.Output!).RootElement;
    }

    private static ToolExecutionContext Context() => new()
    {
        WorkspaceId = WorkspaceId,
        SessionId = SessionId,
        AgentInstanceId = AgentId,
    };
}
