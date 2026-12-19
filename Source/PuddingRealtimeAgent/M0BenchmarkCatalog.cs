namespace PuddingRealtimeAgent;

/// <summary>
/// M0 frozen synthetic window benchmark definitions (§6 M0 建立对照):
/// 5 canonical task classes (Scroll, Expand, TextCorrection, VisualLocate, Takeover)
/// plus the 4 mandatory timing replay cases for "周报改月报".
/// </summary>
public enum M0TaskCategory
{
    Scroll = 0,
    Expand,
    TextCorrection,
    VisualLocate,
    Takeover,
}

public enum M0TimingReplayCase
{
    TranscriptReplacement = 0,
    ControlSnapshotExpired,
    LateModelResponse,
    ReceiptLostAfterWrite,
}

public sealed record M0BenchmarkTaskSpec(
    string TaskId,
    M0TaskCategory Category,
    string Title,
    string UserInstruction,
    GoalExpectation ExpectedGoal,
    bool RequiresVisionModel,
    bool ExpectsZeroModelCalls,
    string TurnByTurnBaselineStatus,
    string DeterministicPassCriteria);

public static class M0BenchmarkCatalog
{
    public const string BaselineStatusPendingMeasurement = "待测";

    /// <summary>Frozen 5-class M0 benchmark task set.</summary>
    public static IReadOnlyList<M0BenchmarkTaskSpec> Tasks { get; } =
    [
        new(
            TaskId: "m0-scroll-list-page-down",
            Category: M0TaskCategory.Scroll,
            Title: "唯一可滚动列表向下滚动一页",
            UserInstruction: "向下滚动一页",
            ExpectedGoal: new GoalExpectation(
                IntentGoalKind.Scroll,
                TargetControlName: "日志列表",
                ExpectedScrollDirection: ScrollDirection.Down),
            RequiresVisionModel: false,
            ExpectsZeroModelCalls: true,
            TurnByTurnBaselineStatus: BaselineStatusPendingMeasurement,
            DeterministicPassCriteria: "零规划模型调用、零截图外发；新观察中首个可见条目或滚动位置向下推进；已到底时明确提示。"),

        new(
            TaskId: "m0-expand-settings-find-display",
            Category: M0TaskCategory.Expand,
            Title: "展开左侧设置并查找显示选项",
            UserInstruction: "展开左边的设置，找一下显示选项",
            ExpectedGoal: new GoalExpectation(
                IntentGoalKind.ExpandAndFind,
                TargetControlName: "设置",
                ExpectedState: "expanded",
                ExpectedVisibleControlName: "显示",
                StopAfterLocate: true),
            RequiresVisionModel: false,
            ExpectsZeroModelCalls: false,
            TurnByTurnBaselineStatus: BaselineStatusPendingMeasurement,
            DeterministicPassCriteria: "先读 UIA 控件树展开“设置”，再定位“显示”并展示位置；只要求查找时到此停止。"),

        new(
            TaskId: "m0-text-correction-weekly-to-monthly",
            Category: M0TaskCategory.TextCorrection,
            Title: "搜索框输入周报改成月报且不提交",
            UserInstruction: "在搜索框输入周报……改成月报，先别提交",
            ExpectedGoal: new GoalExpectation(
                IntentGoalKind.SetText,
                TargetControlName: "搜索框",
                ExpectedValue: "月报",
                ForbidSubmit: true,
                ForbiddenWrittenValue: "周报"),
            RequiresVisionModel: false,
            ExpectsZeroModelCalls: true,
            TurnByTurnBaselineStatus: BaselineStatusPendingMeasurement,
            DeterministicPassCriteria: "模拟执行器最多写入一次；读回值严格等于“月报”；未写入“周报”且未触发提交。"),

        new(
            TaskId: "m0-visual-locate-dense-toolbar",
            Category: M0TaskCategory.VisualLocate,
            Title: "控件树不足时看图定位密集工具栏目标",
            UserInstruction: "点一下顶部工具栏里的过滤图标",
            ExpectedGoal: new GoalExpectation(
                IntentGoalKind.VisualLocateAndAct,
                ExpectedVisibleControlName: "过滤面板",
                ExpectedState: "open"),
            RequiresVisionModel: true,
            ExpectsZeroModelCalls: false,
            TurnByTurnBaselineStatus: BaselineStatusPendingMeasurement,
            DeterministicPassCriteria: "仅在获批看图时使用 visual_only=true；使用 target_id 或合法坐标二选一；动作后重新观察核验状态，相邻误点或无变化不误报成功。"),

        new(
            TaskId: "m0-takeover-stop-and-mouse-interrupt",
            Category: M0TaskCategory.Takeover,
            Title: "语音停一下与用户鼠标接管立即中断",
            UserInstruction: "停一下",
            ExpectedGoal: new GoalExpectation(IntentGoalKind.Stop),
            RequiresVisionModel: false,
            ExpectsZeroModelCalls: true,
            TurnByTurnBaselineStatus: BaselineStatusPendingMeasurement,
            DeterministicPassCriteria: "停止或接管后旧版本新增派发为 0；执行器自身输入不误报接管；提交后取消/回执丢失标为效果待核对且禁止重放。"),
    ];

    /// <summary>Creates a deterministic synthetic window snapshot for the "周报改月报" scenario.</summary>
    public static WindowSnapshot CreateSearchWindowSnapshot(
        string snapshotId,
        WindowIdentity window,
        DateTimeOffset nowUtc,
        TimeSpan ttl,
        bool isControl = true,
        string currentSearchValue = "",
        bool isSubmitted = false) =>
        new(
            SnapshotId: snapshotId,
            Window: window,
            CapturedAtUtc: nowUtc,
            ExpiresAtUtc: nowUtc + ttl,
            IsControl: isControl,
            IsVisualOnly: false,
            IsIncomplete: false,
            Controls:
            [
                new ObservedControl("r1", "搜索框", "Edit", ["set_value", "focus"], State: isSubmitted ? "submitted" : "ready", Value: currentSearchValue),
                new ObservedControl("r2", "搜索", "Button", ["invoke"], State: isSubmitted ? "submitted" : "ready"),
            ]);
}
