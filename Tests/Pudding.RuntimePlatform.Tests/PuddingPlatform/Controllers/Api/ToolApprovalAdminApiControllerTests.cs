using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tools;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingRuntime.Services.Tools;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>
/// 管理 API 的来源（source）契约回归网。
/// <para>
/// 事故背景（2026-09-21）：后端 `ToolApprovalAllowlistRuleSource` 追加 `Classifier`（提交 `34e41dfb`）后，
/// 本控制器没有同步，产生两处**真实缺陷**：
/// ① `FormatSource` 用 `_ =&gt; "human"` 兜底 ⇒ **分类器落的规则被当作 `human` 上报**（审计溯源字段报错）；
/// ② `TryParseSource` 不认 `classifier` ⇒ 前端编辑/禁用分类器规则时收到 **400**（管理端无法管理该来源的规则）。
/// 本文件钉住这两条，避免"后端加来源、前端/管理 API 漏同步"再次复发。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class ToolApprovalAdminApiControllerTests
{
    private const string ClassifierSource = "classifier";

    private static ToolApprovalAdminApiController CreateController()
        => CreateControllerWithAudit().Controller;

    private static (ToolApprovalAdminApiController Controller, InMemoryToolApprovalAuditStore Audit) CreateControllerWithAudit()
    {
        var audit = new InMemoryToolApprovalAuditStore();
        return (new ToolApprovalAdminApiController(new InMemoryToolApprovalAllowlistStore(), audit, null!)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = Actor("admin") } }
        }, audit);
    }

    private static ClaimsPrincipal Actor(string role) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "rule-manager"), new Claim(ClaimTypes.Role, role)], "test"));

    [TestMethod]
    public async Task RuleAccessRequiresManageOnStoredScopeAndDestination()
    {
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        var user = new AppUserEntity { UserId = "rule-manager", UserType = UserType.SimpleUser, Email = "rules@example.test" };
        var membership = db.WorkspaceMembers.Add(new() { User = user, Workspace = workspace, AccessLevel = WorkspaceAccessPolicy.Write });
        await db.SaveChangesAsync();

        var store = new InMemoryToolApprovalAllowlistStore();
        var http = new DefaultHttpContext { User = Actor("admin") };
        var controller = new ToolApprovalAdminApiController(store, new InMemoryToolApprovalAuditStore(), db)
            { ControllerContext = new() { HttpContext = http } };
        var globalId = await CreateRuleAsync(controller, ClassifierSource);
        var local = Mutation(ClassifierSource) with { WorkspaceId = "default" };
        var created = Assert.IsInstanceOfType<CreatedAtActionResult>(await controller.CreateAllowlistRule(local, default));
        var localId = ReadRuleId(created.Value)!;
        var other = local with { WorkspaceId = "other" };
        var foreign = Assert.IsInstanceOfType<CreatedAtActionResult>(await controller.CreateAllowlistRule(other, default));
        var foreignId = ReadRuleId(foreign.Value)!;

        static void Denied(IActionResult result) =>
            Assert.AreEqual(403, Assert.IsInstanceOfType<ObjectResult>(result).StatusCode);
        http.User = Actor("user");
        Denied(await controller.CreateAllowlistRule(local, default));
        Denied(await controller.GetAllowlistRule(localId, default));
        Denied(await controller.DisableAllowlistRule(localId, default));
        membership.Entity.AccessLevel = WorkspaceAccessPolicy.Manage;
        await db.SaveChangesAsync();

        foreach (var id in new[] { foreignId, globalId })
        {
            Denied(await controller.GetAllowlistRule(id, default));
            Denied(await controller.UpdateAllowlistRule(id, local, default));
            Denied(await controller.DisableAllowlistRule(id, default));
            Assert.AreEqual(ToolApprovalAllowlistRuleStatus.Enabled, (await store.GetAsync(id, default))!.Status);
        }
        Denied(await controller.UpdateAllowlistRule(localId, other, default));
        Denied(await controller.UpdateAllowlistRule(localId, Mutation(ClassifierSource), default));
        Assert.IsInstanceOfType<OkObjectResult>(await controller.GetAllowlistRule(localId, default));
        Assert.IsInstanceOfType<OkObjectResult>(await controller.UpdateAllowlistRule(localId, local, default));
        Assert.IsInstanceOfType<NoContentResult>(await controller.DisableAllowlistRule(localId, default));
    }

    private static ToolApprovalAdminApiController.AllowlistRuleMutationDto Mutation(
        string? source,
        string status = "enabled")
        => new()
        {
            ToolId = "shell",
            Command = "dir",
            Source = source,
            Status = status,
        };

    private static string? ReadString(object? payload, string property)
        => payload?.GetType().GetProperty(property)?.GetValue(payload)?.ToString();

    /// <summary>
    /// 读取 <c>MapRule</c> 返回对象上的 RuleId。
    /// 注意：这里读的是<span>未序列化</span>的匿名对象，属性名与 C# 声明一致（<c>RuleId</c>）——
    /// 只有 <c>MapRule</c> 里显式写成 <c>source = ...</c>/<c>status = ...</c> 的两个属性才是小写。
    /// （线上 JSON 的 camelCase 由 MVC 的序列化策略产生，与前端 DTO 一致。）
    /// </summary>
    private static string? ReadRuleId(object? payload) => ReadString(payload, "RuleId");

    private static async Task<string> CreateRuleAsync(
        ToolApprovalAdminApiController controller,
        string? source)
    {
        var result = await controller.CreateAllowlistRule(Mutation(source), CancellationToken.None);
        var created = result as CreatedAtActionResult;
        Assert.IsNotNull(created, $"预期创建成功，实际为 {result.GetType().Name}。");
        var ruleId = ReadRuleId(created.Value);
        Assert.IsFalse(string.IsNullOrWhiteSpace(ruleId), "创建结果必须带回 RuleId。");
        return ruleId!;
    }

    [TestMethod]
    public async Task CreateAllowlistRule_AcceptsClassifierSource_AndEchoesItBack()
    {
        var controller = CreateController();

        var result = await controller.CreateAllowlistRule(
            Mutation(ClassifierSource),
            CancellationToken.None);

        var created = result as CreatedAtActionResult;
        Assert.IsNotNull(created, $"分类器来源必须可创建，实际为 {result.GetType().Name}。");
        Assert.AreEqual(ClassifierSource, ReadString(created.Value, "source"));
    }

    [TestMethod]
    public async Task UpdateAllowlistRule_ClassifierRule_IsEditable_AndSourceIsPreserved()
    {
        var controller = CreateController();
        var ruleId = await CreateRuleAsync(controller, ClassifierSource);

        var result = await controller.UpdateAllowlistRule(
            ruleId,
            Mutation(ClassifierSource, status: "disabled"),
            CancellationToken.None);

        var ok = result as OkObjectResult;
        Assert.IsNotNull(
            ok,
            "分类器来源的规则必须可在管理端修改（禁用/编辑）——曾因 TryParseSource 不认 classifier 而返回 400。");
        Assert.AreEqual(ClassifierSource, ReadString(ok.Value, "source"));
        Assert.AreEqual("disabled", ReadString(ok.Value, "status"));
    }

    [TestMethod]
    public async Task GetAllowlistRule_ClassifierRule_ReportsClassifierSource_NotHuman()
    {
        var controller = CreateController();
        var ruleId = await CreateRuleAsync(controller, ClassifierSource);

        var result = await controller.GetAllowlistRule(ruleId, CancellationToken.None);

        var ok = result as OkObjectResult;
        Assert.IsNotNull(ok);
        var source = ReadString(ok.Value, "source");
        Assert.AreNotEqual(
            "human",
            source,
            "分类器落的规则绝不能被上报为 human —— 审计溯源字段报错会让操作者误判规则的来源。");
        Assert.AreEqual(ClassifierSource, source);
    }

    [TestMethod]
    public async Task UnknownSource_ReturnsBadRequest()
    {
        var controller = CreateController();

        var result = await controller.CreateAllowlistRule(
            Mutation("audit_agent_v2"),
            CancellationToken.None);

        Assert.IsInstanceOfType<BadRequestObjectResult>(
            result,
            "不认识的来源必须 fail-closed，而不是被静默归到某个来源。");
    }

    [TestMethod]
    public async Task ListAuditEvents_FiltersByStableWireName_ForFullAccessEvents()
    {
        // 钉住事件名 wire 契约：完全访问类事件必须能被稳定的 snake_case 名字筛出。
        // 曾因管理 API 私有映射只有 13 条分支 ⇒ 兜底名丢下划线（fullaccessgranted）
        // ⇒ 前端传 full_access_granted **永远匹配不上**，审计筛选对该类事件失效。
        var (controller, audit) = CreateControllerWithAudit();
        await audit.SaveAsync(
            new ToolApprovalAuditEvent
            {
                EventId = "taa_test_full_access",
                EventType = ToolApprovalAuditEventType.FullAccessGranted,
                Reason = "full access granted (test)",
                CreatedAtUtc = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        var result = await controller.ListAuditEvents(
            eventType: "full_access_granted",
            ct: CancellationToken.None);

        var ok = result as OkObjectResult;
        Assert.IsNotNull(ok);
        var itemsProperty = ok.Value!.GetType().GetProperty("items");
        Assert.IsNotNull(itemsProperty, "审计列表必须返回 items。");
        var items = ((System.Collections.IEnumerable)itemsProperty.GetValue(ok.Value)!).Cast<object>().ToArray();
        Assert.HasCount(
            1,
            items,
            "按稳定 wire 名 full_access_granted 必须能筛出该事件（否则管理端无法审查完全访问行为）。");
    }

    [TestMethod]
    public async Task NullSource_DefaultsToHuman()
    {
        var controller = CreateController();

        var ruleId = await CreateRuleAsync(controller, source: null);
        var result = await controller.GetAllowlistRule(ruleId, CancellationToken.None);

        var ok = result as OkObjectResult;
        Assert.IsNotNull(ok);
        Assert.AreEqual("human", ReadString(ok.Value, "source"), "缺省来源保持既有行为：human。");
    }
}
