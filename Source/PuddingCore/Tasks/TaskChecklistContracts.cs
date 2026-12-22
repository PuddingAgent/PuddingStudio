namespace PuddingCode.Tasks;

/// <summary>
/// 工作项结构化验收清单条目（逐条可勾验、可绑定实证）。
/// 与 <c>acceptanceCriteria</c> 单块纯文本互为补充：验收清单是逐条硬契约，未全部 passed 前门禁锁死完成结算。
/// </summary>
public sealed record TaskChecklistItem
{
    public required string ItemId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string TaskId { get; init; }
    public required long SortOrder { get; init; }
    public required string Title { get; init; }
    /// <summary>验证方式：见 <see cref="TaskChecklistRules.AllowedCheckKinds"/>。</summary>
    public required string CheckKind { get; init; }
    /// <summary>验证状态：pending / passed / failed。</summary>
    public required string Status { get; init; }
    /// <summary>实证引用（提交 sha / 测试报告路径 / 命令输出路径）。</summary>
    public string? EvidenceRef { get; init; }
    /// <summary>核验者标识（智能体 id 或 user id）。</summary>
    public string? VerifiedBy { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>工作项验收清单的业务约束（存储层强制校验，失败抛 InvalidOperationException 错误码）。</summary>
public static class TaskChecklistRules
{
    /// <summary>单条验收项标题最大长度。</summary>
    public const int MaxTitleLength = 200;

    public const string Pending = "pending";
    public const string Passed = "passed";
    public const string Failed = "failed";

    /// <summary>验证方式（小写）：自动测试 / 文件存在 / 命令退出码为 0 / 独立核验 / 人工确认。</summary>
    public static readonly IReadOnlyList<string> AllowedCheckKinds =
    [
        "auto_test", "file_exists", "command_exit_zero", "independent_review", "manual",
    ];

    public static readonly IReadOnlyList<string> AllowedStatuses = [Pending, Passed, Failed];

    public const string TitleRequired = "task_checklist_title_required";
    public const string TitleTooLong = "task_checklist_title_too_long";
    public const string KindInvalid = "task_checklist_kind_invalid";
    public const string StatusInvalid = "task_checklist_status_invalid";
    public const string ItemNotFound = "task_checklist_item_not_found";
    public const string TaskNotFound = "task_checklist_task_not_found";

    public static bool IsAllowedKind(string? kind)
        => kind is not null && AllowedCheckKinds.Contains(kind, StringComparer.Ordinal);

    public static bool IsAllowedStatus(string? status)
        => status is not null && AllowedStatuses.Contains(status, StringComparer.Ordinal);

    /// <summary>
    /// 按单据类型返回默认验收模板（标题 + 验证方式）。用于新建单据/首轮分析时自动带出必验项。
    /// 未知或空类型回落为 <c>task</c> 模板，不抛错。
    /// </summary>
    public static IReadOnlyList<(string Title, string CheckKind)> DefaultTemplatesFor(string? workItemKind)
        => (workItemKind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "requirement" =>
            [
                ("拆解的子任务均通过独立验证", "independent_review"),
                ("需求级验收清单逐条附实证通过", "manual"),
                ("代码已无冲突合入目标分支", "manual"),
            ],
            "defect" =>
            [
                ("新增可稳定取红的回归测试（修复前红、修复后绿）", "auto_test"),
                ("自动化编译与回归测试通过", "command_exit_zero"),
                ("独立验收智能体核验通过", "independent_review"),
            ],
            "issue" =>
            [
                ("给出有代码或日志依据的根因/解答结论，或已关联转化后的正式单据", "manual"),
            ],
            _ =>
            [
                ("约定交付物已落盘可查", "file_exists"),
                ("绑定模块编译与测试全绿", "command_exit_zero"),
                ("独立核验签署通过", "independent_review"),
            ],
        };
}

/// <summary>
/// 工作项验收清单存储。条目按 workspace + task 隔离；
/// 排序按 SortOrder 升序、同序按创建时间（客户端确定性排序）。
/// </summary>
public interface ITaskChecklistStore
{
    /// <summary>列出某张任务的验收清单。</summary>
    Task<IReadOnlyList<TaskChecklistItem>> ListAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default);

    /// <summary>新增验收条目。SortOrder 未指定时追加到末尾；checkKind 未指定时用 manual。任务不存在抛 TaskNotFound。</summary>
    Task<TaskChecklistItem> CreateAsync(
        string workspaceId,
        string taskId,
        string title,
        string? checkKind = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>局部更新验收条目（null 表示不改该字段）。</summary>
    Task<TaskChecklistItem> UpdateAsync(
        string workspaceId,
        string taskId,
        string itemId,
        string? title = null,
        string? checkKind = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>删除验收条目；不存在返回 false。</summary>
    Task<bool> DeleteAsync(
        string workspaceId,
        string taskId,
        string itemId,
        CancellationToken ct = default);

    /// <summary>
    /// 设置某条目的验证状态。status=passed/failed 时写入 verified_at_utc，并可附带 evidence_ref / verified_by（null 保留原值）；
    /// status=pending 时清空 verified_at_utc / verified_by / evidence_ref。
    /// </summary>
    Task<TaskChecklistItem> SetStatusAsync(
        string workspaceId,
        string taskId,
        string itemId,
        string status,
        string? evidenceRef = null,
        string? verifiedBy = null,
        CancellationToken ct = default);

    /// <summary>
    /// 按任务的 workItemKind 自动生成默认验收清单（幂等：已有条目时原样返回，不重复生成）。
    /// 任务不存在抛 TaskNotFound。
    /// </summary>
    Task<IReadOnlyList<TaskChecklistItem>> SeedDefaultsAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default);
}
