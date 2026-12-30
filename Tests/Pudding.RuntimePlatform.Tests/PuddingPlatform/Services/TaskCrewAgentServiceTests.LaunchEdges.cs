using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingChatScope;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

/// <summary>
/// 「任务型智能体」启动链路（POST /tasks/launch / TaskLaunchService）补充用例：
/// 校验边界、伪造字段强制置空、验收清单去重/默认模板、引导语与模块归属。
/// 编号对应任务书 L-1..L-14（见 .work/task-agent-tests-fce0cb5b/20261223/SPEC.md）。
/// </summary>
public sealed partial class TaskCrewAgentServiceTests
{
    // L-1：title 为空串/空白 → 422，不落任何数据。
    [TestMethod]
    public async Task Launch_L1_BlankTitle_Returns422_AndCreatesNothing()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        await using var db = _factory.CreateDbContext();
        var before = await db.WorkspaceTasks.CountAsync();
        foreach (var title in new[] { "", "   ", "\t" })
        {
            var result = await f.Controller.Launch("ws", new() { Title = title }, f.Launcher);
            var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
            Assert.AreEqual(422, obj.StatusCode);
        }
        Assert.AreEqual(before, await db.WorkspaceTasks.CountAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
    }

    // L-2：无身份 → Forbid，不落任何数据。
    [TestMethod]
    public async Task Launch_L2_NoIdentity_Forbids_AndWritesNothing()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        await using var db = _factory.CreateDbContext();
        var before = await db.WorkspaceTasks.CountAsync();
        f.Controller.ControllerContext = new()
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
        };
        var result = await f.Controller.Launch("ws", new() { Title = "无身份" }, f.Launcher);
        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        Assert.AreEqual(before, await db.WorkspaceTasks.CountAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
    }

    // L-3：验收条目恰好 MaxTitleLength 通过；+1 返回 422。
    [TestMethod]
    public async Task Launch_L3_ChecklistTitleBoundary_MaxPasses_OverMaxReturns422()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var ok = await f.Controller.Launch("ws",
            new() { Title = "边界", ChecklistItems = [new string('验', TaskChecklistRules.MaxTitleLength)] }, f.Launcher);
        Assert.IsInstanceOfType<CreatedAtActionResult>(ok.Result);
        await using var db = _factory.CreateDbContext();
        Assert.IsTrue(await db.TaskChecklistItems.AnyAsync(i =>
            i.Title.Length == TaskChecklistRules.MaxTitleLength));
        var tooLong = await f.Controller.Launch("ws",
            new() { Title = "越界", ChecklistItems = [new string('验', TaskChecklistRules.MaxTitleLength + 1)] }, f.Launcher);
        Assert.AreEqual(422, ((ObjectResult)tooLong.Result!).StatusCode);
        Assert.AreEqual(1, await db.WorkspaceTasks.CountAsync(t => t.Title == "边界"));
        Assert.IsFalse(await db.WorkspaceTasks.AnyAsync(t => t.Title == "越界"));
    }

    // L-4：伪造 preferredAgentId / autoDispatchEnabled=true / allowAgentFallback=true 被强制覆盖。
    [TestMethod]
    public async Task Launch_L4_ForcesPreferredAgentAutoDispatchAndFallbackOff()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "伪造字段", PreferredAgentId = "spoofed-agent",
            AutoDispatchEnabled = true, AllowAgentFallback = true
        }, "user", null, default);
        Assert.AreNotEqual("spoofed-agent", receipt.Task.PreferredAgentId);
        Assert.AreEqual(receipt.AgentId, receipt.Task.PreferredAgentId);
        Assert.IsFalse(receipt.Task.AutoDispatchEnabled);
        Assert.IsFalse(receipt.Task.AllowAgentFallback);
    }

    // L-9：只有可直接派发的单据才生成引导语和验收清单。
    [TestMethod]
    public async Task Launch_L9_WorkItemKindInstruction_AndChecklistSection()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var cases = new (WorkItemKind Kind, string Prefix)[]
        {
            (WorkItemKind.Requirement, "先将需求细化"),
            (WorkItemKind.Defect, "先复现缺陷"),
            (WorkItemKind.Task, "核对验收标准"),
        };
        await using var db = _factory.CreateDbContext();
        foreach (var (kind, prefix) in cases)
        {
            var receipt = await f.Launcher.LaunchAsync(new()
            {
                WorkspaceId = "ws", Title = $"引导语-{kind}", WorkItemKind = kind
            }, "user", ["验收甲", "验收乙"], default);
            var payload = (await db.TaskDispatchOutbox.SingleAsync(o => o.TaskId == receipt.Task.TaskId)).EnvelopePayload;
            var description = TaskDispatchSerialization.Deserialize(payload).Description!;
            var trimmed = description.TrimStart();
            Assert.IsTrue(trimmed.StartsWith(prefix, StringComparison.Ordinal),
                $"{kind} 引导语应以「{prefix}」开头，实际：{description}");
            Assert.IsTrue(trimmed.IndexOf(prefix, StringComparison.Ordinal) <
                trimmed.IndexOf("验收清单：", StringComparison.Ordinal), "引导语应位于验收清单段之前");
            StringAssert.Contains(description, "验收清单：");
            StringAssert.Contains(description, "- 验收甲");
            StringAssert.Contains(description, "- 验收乙");
        }
    }

    [TestMethod]
    public async Task Launch_IssueOrPendingDefect_RequiresTriageBeforeCreatingAnything()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        await using var db = _factory.CreateDbContext();
        var before = await db.WorkspaceTasks.CountAsync();

        // 即使沿用默认的 accepted，问题也必须先经分诊转为缺陷或需求。
        var result = await f.Controller.Launch("ws", new() { Title = "待排查", WorkItemKind = "issue" }, f.Launcher);
        var conflict = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.AreEqual("task.triage_required", Assert.IsInstanceOfType<TaskErrorResponse>(conflict.Value).Code);

        var error = await Assert.ThrowsAsync<TaskStoreException>(() => f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "待确认", WorkItemKind = WorkItemKind.Defect, TriageState = "pending_triage"
        }, "user", null, default));
        Assert.AreEqual(TaskErrorCode.TaskTriageRequired, error.ErrorCode);
        Assert.AreEqual(before, await db.WorkspaceTasks.CountAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
    }

    // L-10：checklistItems 含重复/首尾空白 → trim 后去重并保留首次出现顺序。
    [TestMethod]
    public async Task Launch_L10_ChecklistTrimmedDeduplicated_PreservingFirstOrder()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "去重" }, "user",
            ["  第二条  ", "第一条", "第二条"], default);
        await using var db = _factory.CreateDbContext();
        var titles = await db.TaskChecklistItems.Where(i => i.TaskId == receipt.Task.TaskId)
            .OrderBy(i => i.SortOrder).Select(i => i.Title).ToArrayAsync();
        CollectionAssert.AreEqual(new[] { "第二条", "第一条" }, titles);
    }

    // L-11：title 去首尾空白落库；description 原样保留。
    [TestMethod]
    public async Task Launch_L11_TitleTrimmed_DescriptionPreservedVerbatim()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "  首尾空白任务  ", Description = "  描述原样保留  "
        }, "user", null, default);
        Assert.AreEqual("首尾空白任务", receipt.Task.Title);
        Assert.AreEqual("  描述原样保留  ", receipt.Task.Description);
    }

    // L-12：writeScopes 命中模块 DefaultWriteScopes 时自动写入 ModuleId；未命中为 null。
    [TestMethod]
    public async Task Launch_L12_WriteScopesMatchingModule_SetsModuleId_OtherwiseNull()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var module = await new TaskModuleStore(_factory, TimeProvider.System)
            .CreateAsync("ws", "界面", defaultWriteScopes: ["src/ui"]);
        var hit = await f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "命中模块", WritePlan = new TaskWritePlan(null, ["src/ui/page.tsx"], null, null)
        }, "user", null, default);
        Assert.AreEqual(module.ModuleId, hit.Task.ModuleId);
        var miss = await f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "未命中模块", WritePlan = new TaskWritePlan(null, ["docs/readme.md"], null, null)
        }, "user", null, default);
        Assert.IsNull(miss.Task.ModuleId);
    }

    // L-13：负责人名称/角色/模板 为 `负责人 · {title}` / owner / general-assistant。
    [TestMethod]
    public async Task Launch_L13_OwnerNameRoleAndTemplate()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "负责人命名" }, "user", null, default);
        var owner = (await _service.ReadCallerAsync("ws", receipt.AgentId, default))!;
        Assert.AreEqual("负责人 · 负责人命名", owner.DisplayName);
        Assert.AreEqual("owner", owner.Crew!.RoleTag);
        Assert.AreEqual("general-assistant", owner.TemplateId);
    }

    // L-14：checklistItems 为 null / 空数组 → 产 3 条默认清单；重复 SeedDefaults 不叠加。
    [TestMethod]
    public async Task Launch_L14_NullOrEmptyChecklist_SeedsThreeDefaults_WithoutStacking()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        await using var db = _factory.CreateDbContext();
        var checklistStore = new TaskChecklistStore(_factory, TimeProvider.System);
        var fromNull = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "默认清单-空" }, "user", null, default);
        var fromEmpty = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "默认清单-数组" }, "user", [], default);
        foreach (var id in new[] { fromNull.Task.TaskId, fromEmpty.Task.TaskId })
        {
            var items = await db.TaskChecklistItems.Where(i => i.TaskId == id).OrderBy(i => i.SortOrder).ToListAsync();
            Assert.AreEqual(3, items.Count, $"任务 {id} 应有 3 条默认验收项");
            var seeded = await checklistStore.SeedDefaultsAsync("ws", id);
            Assert.AreEqual(3, seeded.Count);
            Assert.AreEqual(3, await db.TaskChecklistItems.CountAsync(i => i.TaskId == id));
        }
    }

    private sealed class FenceThrow(Exception error) : IWorkAdmissionFence
    {
        public Task<WorkAdmissionDecision> EvaluateAsync(WorkAdmissionFenceInput input, CancellationToken ct = default)
            => throw error;
    }

    // L-5：crew.SpawnAsync 抛 CrewException（模板停用）→ 409「无法创建负责人…」，任务 Cancelled，无 outbox/Attempt。
    [TestMethod]
    public async Task Launch_L5_SpawnCrewException_Returns409_CancelsTask_NoOutbox()
    {
        var f = await LaunchFixtureAsync(templateEnabled: false);
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new() { Title = "模板禁用" }, f.Launcher);
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(409, obj.StatusCode);
        await using var db = _factory.CreateDbContext();
        var created = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.Title == "模板禁用");
        Assert.AreEqual(WorkspaceTaskStatus.Cancelled, created.Status);
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
    }

    // L-6：准备阶段被他人 patch 使 version+1 后再失败 → 不取消该卡（version 守卫），outbox 为空。
    [TestMethod]
    public async Task Launch_L6_VersionBumpedDuringPreparation_DoesNotCancelTask()
    {
        var bumped = false;
        async Task BumpVersion()
        {
            if (bumped) return;
            bumped = true;
            await using var db = _factory.CreateDbContext();
            var entity = await db.WorkspaceTasks.SingleAsync(t => t.Title == "并发改动");
            entity.Version += 1;
            await db.SaveChangesAsync();
        }
        var f = await LaunchFixtureAsync(grant: ChatGrant.Read, beforeGrant: BumpVersion);
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new() { Title = "并发改动" }, f.Launcher);
        Assert.IsTrue(bumped, "钩子应在准备阶段被触发");
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(409, obj.StatusCode);
        await using var check = _factory.CreateDbContext();
        var task = await check.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.Title == "并发改动");
        Assert.AreNotEqual(WorkspaceTaskStatus.Cancelled, task.Status);
        Assert.IsFalse(await check.TaskDispatchOutbox.AnyAsync());
    }

    // L-7：dispatcher 抛非取消异常 → 202，outbox 可重试（failed），任务未取消、指派仍在。
    [TestMethod]
    public async Task Launch_L7_DispatchThrows_Returns202_OutboxRetryable()
    {
        var f = await LaunchFixtureAsync(fence: new FenceThrow(new InvalidOperationException("simulated boom")));
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new() { Title = "派发异常" }, f.Launcher);
        var accepted = Assert.IsInstanceOfType<AcceptedAtActionResult>(result.Result);
        var receipt = (TaskLaunchDto)accepted.Value!;
        Assert.AreEqual("failed", receipt.DispatchStatus);
        Assert.AreNotEqual("Cancelled", receipt.Task.Status);
        Assert.IsNotNull(receipt.Task.ActiveAssignmentId);
        await using var db = _factory.CreateDbContext();
        var outbox = await db.TaskDispatchOutbox.SingleAsync(o => o.TaskId == receipt.Task.TaskId);
        Assert.AreEqual("failed", outbox.Status);
        StringAssert.Contains(outbox.LastError!, "simulated boom");
    }

    // L-8：派发进入 Dead → HTTP 409，回执为可读 TaskLaunchDto（DispatchStatus=dead）。
    [TestMethod]
    public async Task Launch_L8_DispatchDead_Returns409_WithLaunchDto()
    {
        var f = await LaunchFixtureAsync(fence: new FenceThrow(
            new TaskStoreException(TaskErrorCode.TaskStateConflict, "simulated state conflict")));
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new() { Title = "死信" }, f.Launcher);
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(409, obj.StatusCode);
        var receipt = Assert.IsInstanceOfType<TaskLaunchDto>(obj.Value);
        Assert.AreEqual("dead", receipt.DispatchStatus);
        await using var db = _factory.CreateDbContext();
        var outbox = await db.TaskDispatchOutbox.SingleAsync(o => o.TaskId == receipt.Task.TaskId);
        Assert.AreEqual("dead", outbox.Status);
        StringAssert.Contains(outbox.LastError!, "terminal_dispatch_conflict");
    }

    // L-15：另一 actor / 另一 workspace 用同一 (agentId, taskId) 调 ensure-scoped 被拒，不能借共享 sessionId 拿权限。
    [TestMethod]
    public async Task Launch_L15_EnsureScoped_OtherActorOrWorkspace_Rejected()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "归属边界" }, "user", null, default);
        var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, receipt.AgentId, receipt.Task.TaskId);
        var otherActor = key with { OwnerUserId = "intruder" };
        Assert.IsNull(await f.Chats.EnsureSessionAsync(otherActor, receipt.SessionId));
        Assert.IsNull(await f.Chats.EnsureSessionAsync(otherActor));
        Assert.IsFalse(await f.Chats.CanAccessAsync(otherActor, receipt.SessionId, ChatOperation.Open));
        Assert.IsFalse(await f.Chats.CanAccessAsync(otherActor, receipt.SessionId, ChatOperation.History));
        Assert.IsFalse(await f.Chats.CanAccessAsync(otherActor, receipt.SessionId, ChatOperation.Submit));
        var otherWs = key with { WorkspaceId = "other" };
        Assert.IsNull(await f.Chats.EnsureSessionAsync(otherWs, receipt.SessionId));
        Assert.IsFalse(await f.Chats.CanAccessAsync(otherWs, receipt.SessionId, ChatOperation.Open));
    }

    // L-16：EnsureSessionAsync 返回的 sessionId 与 key.TaskSessionId() 不一致 → 409，任务回滚、owner 回收。
    [TestMethod]
    public async Task Launch_L16_SessionIdMismatch_Returns409_AndUnwindsOwner()
    {
        var fakeChats = new Mock<IScopedChatSessionService>();
        fakeChats.Setup(c => c.EnsureSessionAsync(It.IsAny<ScopedSessionKey>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ScopedSessionKey k, string? _, CancellationToken _) =>
                new ScopedSessionBinding(k.TaskSessionId() + "-other", k.Scope, false));
        var f = await LaunchFixtureAsync(chatsOverride: fakeChats.Object);
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new() { Title = "会话错配" }, f.Launcher);
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(409, obj.StatusCode);
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.Title == "会话错配");
        Assert.AreEqual(WorkspaceTaskStatus.Cancelled, task.Status);
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsNotNull((await _service.ListAsync("ws", task.TaskId, true, default)).Single().ReclaimedAtUtc);
    }

    // L-17：终态 Cancelled / Failed / Archived 后重开 ensure-scoped → 只读会话、Submit 拒绝、History 允许。
    [TestMethod]
    public async Task Launch_L17_TerminalStates_ReopenEnsureScoped_ReadOnlyHistoryOnly()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        foreach (var kind in new[] { "cancelled", "failed", "archived" })
        {
            var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = $"终态-{kind}" }, "user", null, default);
            var id = receipt.Task.TaskId;
            var stopped = await f.Commands.StopAsync("ws", id, receipt.Task.Version, "user", default);
            if (kind == "failed")
            {
                await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.MarkFailed, stopped.Version,
                    updatedBy: "user", reason: "模拟失败");
            }
            else
            {
                var cancelled = await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.Cancel,
                    stopped.Version, updatedBy: "user", reason: "模拟取消");
                if (kind == "archived")
                    await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.Archive, cancelled.Version,
                        updatedBy: "user", reason: "模拟归档");
            }
            var worker = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
            using (worker)
            {
                await worker.ProcessOnceAsync(default);
                await worker.ProcessOnceAsync(default);
            }
            var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, receipt.AgentId, id);
            var binding = await f.Chats.EnsureSessionAsync(key, receipt.SessionId);
            Assert.IsNotNull(binding, $"{kind}: 应返回既有会话绑定");
            Assert.IsTrue(binding!.ReadOnly, $"{kind}: 终态后重开应为只读会话");
            Assert.IsTrue(await f.Chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.History), $"{kind}: History 应允许");
            Assert.IsFalse(await f.Chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.Submit), $"{kind}: Submit 应拒绝");
            var again = await f.Chats.EnsureSessionAsync(key);
            Assert.IsTrue(again is null || again.ReadOnly, $"{kind}: 无 sessionId 的 ensure 不能新建可写会话");
        }
    }

    // L-18：已结单的 TaskBound 负责人再次被事件命中 → 不再产生执行（冻结后不接新活）。
    [TestMethod]
    public async Task Launch_L18_ClosedOwner_WakeEvent_ProducesNoExecution()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "结单不再接活" }, "user", null, default);
        var id = receipt.Task.TaskId;
        var stopped = await f.Commands.StopAsync("ws", id, receipt.Task.Version, "user", default);
        await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.Close, stopped.Version, updatedBy: "user", reason: "已确认");
        var reclaimer = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
        using (reclaimer)
        {
            await reclaimer.ProcessOnceAsync(default);
            await reclaimer.ProcessOnceAsync(default);
        }
        var owner = (await _service.ReadCallerAsync("ws", receipt.AgentId, default))!;
        Assert.IsTrue(owner.IsFrozen);
        await ChildAsync(id, "late-child", WorkspaceTaskStatus.Closed, "task.closed", 0);
        using var wake = Worker(provider, new WakeClock(12000));
        await wake.ProcessOnceAsync(default);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(0, await db.AcceptanceBatches.CountAsync());
    }

    // L-19：同标题连续 launch 两次 → 两张独立卡、两个独立 owner、两个不同 sessionId（记录“不幂等”为已知行为）。
    [TestMethod]
    public async Task Launch_L19_SameTitleTwice_CreatesIndependentTasksOwnersSessions()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var first = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "同名任务" }, "user", null, default);
        var second = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "同名任务" }, "user", null, default);
        Assert.AreNotEqual(first.Task.TaskId, second.Task.TaskId);
        Assert.AreNotEqual(first.AgentId, second.AgentId);
        Assert.AreNotEqual(first.SessionId, second.SessionId);
        Assert.AreNotEqual(first.AssignmentId, second.AssignmentId);
    }

    // L-21：结单回收后旧会话仍只读历史；同工作区再 launch 新单 → 新单拿新 owner 新会话，旧会话不受影响。
    [TestMethod]
    public async Task Launch_L21_AfterReclaim_NewLaunchGetsFreshOwner_OldSessionRemainsHistoryOnly()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var first = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "旧单" }, "user", null, default);
        var id = first.Task.TaskId;
        var stopped = await f.Commands.StopAsync("ws", id, first.Task.Version, "user", default);
        await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.Close, stopped.Version, updatedBy: "user", reason: "已确认");
        var reclaimer = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
        using (reclaimer)
        {
            await reclaimer.ProcessOnceAsync(default);
            await reclaimer.ProcessOnceAsync(default);
        }
        var oldKey = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, first.AgentId, id);
        var second = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "新单" }, "user", null, default);
        Assert.AreNotEqual(first.AgentId, second.AgentId);
        Assert.AreNotEqual(first.SessionId, second.SessionId);
        var oldBinding = await f.Chats.EnsureSessionAsync(oldKey, first.SessionId);
        Assert.IsTrue(oldBinding!.ReadOnly);
        Assert.IsTrue(await f.Chats.CanAccessAsync(oldKey, first.SessionId, ChatOperation.History));
        Assert.IsFalse(await f.Chats.CanAccessAsync(oldKey, first.SessionId, ChatOperation.Submit));
        var newKey = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, second.AgentId, second.Task.TaskId);
        Assert.IsFalse((await f.Chats.EnsureSessionAsync(newKey, second.SessionId))!.ReadOnly);
    }
}
