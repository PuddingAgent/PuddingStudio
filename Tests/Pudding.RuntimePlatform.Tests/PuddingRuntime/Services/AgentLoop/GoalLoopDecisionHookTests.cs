using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntimeTests.Services.AgentLoop;

/// <summary>
/// 观测期钩子：默认关闭时零开销；开启后只算决策、不改控制流。
/// <para>
/// 这里刻意不测"它会不会真的让 agent 继续跑" —— 因为**它现在不会**。
/// 把没有的能力测成绿的，是最坏的一种测试。
/// </para>
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingRuntime")]
public sealed class GoalLoopDecisionHookTests
{
    /// <summary>
    /// 本机可能在用户作用域持久化 <c>PUDDING_GOAL_OBJECTIVE</c>（开发验证用），
    /// <see cref="GoalLoopDecisionHook"/> 会读它并自动创建目标，使「无目标」用例失真
    /// （期望 Stop/goal-not-active，实际得到 Continue/no-open-items）。
    /// 这里显式隔离，测试不依赖外部环境。
    /// </summary>
    private static string? _savedObjective;

    [TestInitialize]
    public void IsolateGoalBootstrapEnvironment()
    {
        _savedObjective = Environment.GetEnvironmentVariable("PUDDING_GOAL_OBJECTIVE");
        Environment.SetEnvironmentVariable("PUDDING_GOAL_OBJECTIVE", null);
    }

    [TestCleanup]
    public void RestoreGoalBootstrapEnvironment()
        => Environment.SetEnvironmentVariable("PUDDING_GOAL_OBJECTIVE", _savedObjective);

    private static AgentLoopContext Ctx(string sessionId = "s1") => new()
    {
        SessionId = sessionId,
        AgentInstanceId = "a1",
        WorkspaceId = "w1",
        AgentTemplateId = "t1",
        UserMessage = "hi",
        MaxRounds = 10,
    };

    [TestMethod]
    public async Task Disabled_hook_does_nothing()
    {
        var hook = new GoalLoopDecisionHook(new GoalRegistry(), isEnabled: () => false);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(0, hook.DecisionCount);
        Assert.IsNull(hook.LastOutcome);
    }

    [TestMethod]
    public async Task Enabled_hook_records_a_decision_for_a_session_without_goal()
    {
        var hook = new GoalLoopDecisionHook(new GoalRegistry(), isEnabled: () => true);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(1, hook.DecisionCount);
        Assert.IsNotNull(hook.LastOutcome);
        Assert.AreEqual(GoalLoopActionKind.Stop, hook.LastOutcome!.Action);
        Assert.AreEqual(GoalLoopDecider.ReasonNotActive, hook.LastOutcome.ReasonCode);
    }

    /// <summary>
    /// 观测期拿不到真实待办清单，只能上报 openItems=0；按 Decider 的顺序这会落到
    /// 「清单空但未声称完成 → Continue 去收尾」。这是**已知的口径偏差**，等接上真实
    /// 待办来源后才会给出 Stop(no-progress)。测试把这个偏差固定下来，避免以后误以为
    /// 观测期就能判空转。
    /// </summary>
    [TestMethod]
    public async Task Enabled_hook_reports_continue_for_an_active_goal_when_checklist_is_unknown()
    {
        var registry = new GoalRegistry();
        registry.Create("s1", "接完 goal 链路", maxRounds: 5);
        var hook = new GoalLoopDecisionHook(registry, isEnabled: () => true);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(GoalLoopActionKind.Continue, hook.LastOutcome!.Action);
        Assert.AreEqual(GoalLoopDecider.ReasonNothingToDo, hook.LastOutcome.ReasonCode);
    }

    /// <summary>
    /// 真实空转信号：同一工具 + 同一参数连续三次 → 决策给出 Block(loop-detected)。
    /// <para>
    /// 这条测的是「信号能不能真的从工具结果流到决策器」，而不是守卫本身（守卫另有 7 条测试）。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task Three_identical_tool_calls_block_with_loop_detected()
    {
        var registry = new GoalRegistry();
        registry.Create("s1", "接完 goal 链路", maxRounds: 5);
        var hook = new GoalLoopDecisionHook(registry, isEnabled: () => true);

        for (var i = 0; i < 3; i++)
            await hook.OnToolResultTransformingAsync(Ctx(), 1, "file_read", "{\"path\":\"a.cs\"}", null!);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(GoalLoopActionKind.Block, hook.LastOutcome!.Action);
        Assert.AreEqual(GoalLoopDecider.ReasonLoopDetected, hook.LastOutcome.ReasonCode);
    }

    [TestMethod]
    public async Task Different_tool_calls_are_not_a_loop()
    {
        var registry = new GoalRegistry();
        registry.Create("s1", "接完 goal 链路", maxRounds: 5);
        var hook = new GoalLoopDecisionHook(registry, isEnabled: () => true);

        await hook.OnToolResultTransformingAsync(Ctx(), 1, "file_read", "{\"path\":\"a.cs\"}", null!);
        await hook.OnToolResultTransformingAsync(Ctx(), 1, "file_write", "{\"path\":\"a.cs\"}", null!);
        await hook.OnToolResultTransformingAsync(Ctx(), 1, "shell", "{\"command\":\"dir\"}", null!);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreNotEqual(GoalLoopDecider.ReasonLoopDetected, hook.LastOutcome!.ReasonCode);
    }

    [TestMethod]
    public async Task Disabled_hook_does_not_record_tool_signals()
    {
        var hook = new GoalLoopDecisionHook(new GoalRegistry(), isEnabled: () => false);

        for (var i = 0; i < 3; i++)
            await hook.OnToolResultTransformingAsync(Ctx(), 1, "file_read", "{\"path\":\"a.cs\"}", null!);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(0, hook.DecisionCount, "关闭时连信号都不采集");
    }

    /// <summary>
    /// 待办读取抛错时：钩子既不把一次正常结束变成故障，也不因此停止决策 ——
    /// 按设计**吞掉异常并把 openItems 当 0**，于是决策落到 reason=nothing-to-do。
    /// <para>
    /// 这条用例纠正了我自己的一个错误预期：我原以为「读取失败 ⇒ 不该记成决策」，
    /// 实际实现是「读取失败 ⇒ 按 0 继续决策」（见 `CountOpenItemsAsync` 的注释：
    /// 两种误判里「当作清单空」比「当作没推进」安全）。测试按**真实设计**写，不按我的想象写。
    /// </para>
    /// <para>
    /// 仍未直接断言的一点：`finally` 里清掉本轮工具计数的效果在公开面上不可观测
    /// （openItems 为 0 时决策先命中 nothing-to-do，与 progress 无关），所以这里不假装测到。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task Reader_failure_falls_back_to_zero_open_items_and_still_decides()
    {
        var registry = new GoalRegistry();
        registry.Create("s1", "接完 goal 链路", maxRounds: 5);
        var reader = new GoalOpenItemsReader((_, _, _) => throw new InvalidOperationException("boom"));
        var hook = new GoalLoopDecisionHook(registry, isEnabled: () => true, openItemsReader: reader);

        await hook.OnLoopCompleteAsync(Ctx(), "done", AgentLoopStopReason.Done);

        Assert.AreEqual(1, hook.DecisionCount, "读取失败仍要出决策，不能把会话卡住");
        Assert.AreEqual(GoalLoopDecider.ReasonNothingToDo, hook.LastOutcome!.ReasonCode,
            "openItems 回落为 0 ⇒ 落到「清单空 → 继续收尾」");
    }

    [TestMethod]
    public async Task Hook_never_throws_even_for_hostile_input()
    {
        var hook = new GoalLoopDecisionHook(new GoalRegistry(), isEnabled: () => true);

        // null context 是契约外的输入，钩子仍不得抛
        await hook.OnLoopCompleteAsync(null!, "done", AgentLoopStopReason.Done);

        Assert.AreEqual(0, hook.DecisionCount);
    }
}
