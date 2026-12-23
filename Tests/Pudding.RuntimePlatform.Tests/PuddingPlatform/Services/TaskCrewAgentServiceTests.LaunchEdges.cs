using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingChatScope;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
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

    // L-9：四种 workItemKind 引导语正确，验收清单标题拼进「验收清单：」段。
    [TestMethod]
    public async Task Launch_L9_WorkItemKindInstruction_AndChecklistSection()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var cases = new (WorkItemKind Kind, string Prefix)[]
        {
            (WorkItemKind.Requirement, "先将需求细化"),
            (WorkItemKind.Issue, "先排查问题"),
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
}
