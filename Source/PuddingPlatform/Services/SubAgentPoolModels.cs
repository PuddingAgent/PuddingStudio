namespace PuddingPlatform.Services;

/// <summary>
/// 修改池条目展示字段的请求体。
/// <para>
/// 四个字段都是可选的：「没传」= 保持原值。要清空必须显式传空字符串 ——
/// 把 null 当成「清空」会让一次只改头像的请求顺手抹掉备注。
/// </para>
/// </summary>
public sealed class UpdateSubAgentPoolEntryRequest
{
    /// <summary>一句话备注（自由文本，最长 200 字）。</summary>
    public string? Responsibility { get; init; }

    /// <summary>预设图形键（最长 32 字符）。</summary>
    public string? AvatarKey { get; init; }

    /// <summary>能力角色分类短标签（最长 64 字符；仅展示，不参与执行路由）。</summary>
    public string? Role { get; init; }

    /// <summary>
    /// 模型路由 <c>providerId/modelId</c>（最长 128 字符）；传空字符串表示清空（跟随派发方）。
    /// <para>
    /// 只校验形状，不校验该路由是否在资源池注册：控制器拿不到 LLM 注册表，
    /// 而在这里伪造一个「存在性校验」的自由文本会更糟。真正解析失败会在派发时暴露。
    /// </para>
    /// </summary>
    public string? ModelId { get; init; }
}

/// <summary>
/// 池条目的 HTTP 契约（camelCase 由 ASP.NET 默认序列化策略产出）。
/// <para>
/// 刻意放在 Host 内而不是 <c>Pudding.Api.Contracts</c>：后者是跨进程契约，
/// 本端点只供 Web 前端读取，塞进去会让无关进程也被迫跟着版本化。
/// </para>
/// <para>
/// 时间列一律原样透出 <c>agent_pool</c> 里的 ISO-8601 文本（<see cref="string"/>）：
/// 转成 <see cref="DateTime"/> 会把「库里到底存的是什么」这层信息抹掉，
/// 而诊断时恰恰需要看到原文。
/// </para>
/// <para>
/// <b>与任务书的一处差异：</b>任务书列了 <c>lastSuccessAt</c>，但实体里只有布尔
/// <c>last_success</c>（三态：NULL 从未执行 / 0 上次失败 / 1 上次成功），
/// 库里**没有任何「最近成功时刻」的列**。凭空造一个恒为 null 的时间字段会让界面
/// 一直显示「从未成功」——那是假数据。这里改为如实透出 <c>lastSuccess</c>；
/// 若前端确实需要时间轴，应另开一列 <c>last_success_at</c> 并补写入方，属后续切片。
/// </para>
/// </summary>
public sealed class SubAgentPoolEntryDto
{
    /// <summary>稳定池 id（创建后不变，前端用它做 key 与跳转）。</summary>
    public string PoolId { get; init; } = string.Empty;

    /// <summary>池内展示名（未软删时唯一）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>能力角色分类（可枚举的短标签，可能为空）。</summary>
    public string? Role { get; init; }

    /// <summary>一句话职责（自由文本，可能为空）。</summary>
    public string? Responsibility { get; init; }

    /// <summary>预设图形键；为空时前端按 <c>Name + PoolId</c> 确定性生成头像。</summary>
    public string? AvatarKey { get; init; }

    /// <summary>
    /// 团队约定的模型路由 <c>providerId/modelId</c>；为空表示跟随派发方。
    /// <para>
    /// <b>本列在执行路径上生效，但有前提：</b>派活未显式指定 model 时，
    /// <c>SubAgentTool</c> 会先用它解析路由；调用方显式给了 model 则显式值优先。
    /// 所以界面把它显示成「默认模型」是准确的，显示成「强制模型」则不准确。
    /// </para>
    /// </summary>
    public string? ModelId { get; init; }

    /// <summary>创建该条目所用的 agent 模板 id。</summary>
    public string TemplateId { get; init; } = string.Empty;

    /// <summary>当前状态：idle / busy / sleeping / dead。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>累计承接的任务数。</summary>
    public int TaskCount { get; init; }

    /// <summary>最近使用时间（ISO-8601 文本，排序键）。</summary>
    public string LastUsedAt { get; init; } = string.Empty;

    /// <summary>三态：<c>null</c> = 从未执行过；<c>false</c> = 上次失败；<c>true</c> = 上次成功。</summary>
    public bool? LastSuccess { get; init; }

    /// <summary>复用键：恢复该条目的会话靠它，而不是靠名字。</summary>
    public string SubSessionId { get; init; } = string.Empty;

    /// <summary>
    /// 归属父会话 id（创建它的那个会话），可能为空。
    /// <para>
    /// <b>这不只是元数据，是驱动权限：</b><c>SubAgentPool.ExecuteAsync</c> 会用它与
    /// 派发方的 <c>ParentSessionId</c> 比较，不等即抛 <c>PoolOwnershipMismatchException</c>。
    /// 也就是说条目是「会话作用域」的，换一个会话就不认；面板显示它，是为了让
    /// 「为什么在别的对话里用不了这个成员」有据可查，而不是靠猜。
    /// </para>
    /// </summary>
    public string? OwnerSessionId { get; init; }

    /// <summary>条目创建时间（ISO-8601 文本）。</summary>
    public string CreatedAt { get; init; } = string.Empty;

    /// <summary>
    /// 该条目全部历史调用的花费汇总；无任何账本行时为 <c>null</c>。
    /// <para>
    /// <b>为什么用 <c>set</c> 而不是 <c>init</c>：</b>聚合需要先知道有哪些 sub_session_id，
    /// 只能在这条查询之后算；本类其余字段都是 <c>init</c>，此处例外是刻意的。
    /// </para>
    /// <para>
    /// <b>null ≠ 零：</b>null 表示从未产生账本记录，零表示有记录但一条都没计价。
    /// </para>
    /// </summary>
    public SubAgentSpendDto? Spend { get; set; }
}

/// <summary>
/// 运行历史的 HTTP 契约：分页信封。
/// <para>
/// <b>为什么不是裸数组：</b>数组只能表达「有什么」，不能表达「还差什么」。
/// 没有 <see cref="Total"/> 与 <see cref="Truncated"/>，界面就只能把截断后的结果
/// 当成全量展示 —— 那是「仪器谎报」最典型的一种：数字没错，含义错了。
/// </para>
/// <para>
/// <b>时间顺序由 <c>Items</c> 自身的顺序表达：</b>最近的在前，由后端
/// <c>ORDER BY Id DESC</c> 保证，前端不应重排（重排会引入第二套口径）。
/// </para>
/// </summary>
public sealed class SubAgentRunsPageDto
{
    /// <summary>本次返回的运行记录，最近的在前。</summary>
    public IReadOnlyList<SubAgentRunDto> Items { get; init; } = Array.Empty<SubAgentRunDto>();

    /// <summary>该条目全量运行记录条数（不受 <c>limit</c> 影响）。</summary>
    public int Total { get; init; }

    /// <summary>是否因 <c>limit</c> 截断；等价于 <c>Total &gt; Items.Count</c>。</summary>
    public bool Truncated { get; init; }

    /// <summary>
    /// 该条目全部历史调用的花费汇总；无任何账本行时为 <c>null</c>。
    /// <para>
    /// <b>null ≠ 零：</b>null 表示「这个子会话从未产生过账本记录」，零表示「有记录但一条都没计价」。
    /// 前端据此决定是「不显示汇总」还是「全部未计价」。
    /// </para>
    /// </summary>
    public SubAgentSpendDto? Spend { get; init; }
}

/// <summary>
/// 子代理花费汇总（来自 <c>TokenUsageEvents</c> 账本）。
/// <para>
/// <b>为什么金额与未计价计数必须一起返回：</b>资源池缺价格时
/// <c>TokenUsageRecorder</c> 只能写 <c>TotalCost = 0</c>，与「确实免费」在库里无法区分。
/// 账本记录缺价时单列未计价调用，避免把缺价误读为免费。
/// </para>
/// </summary>
public sealed class SubAgentSpendDto
{
    /// <summary>全部账本行的 token 合计（含未计价行）。</summary>
    public long TotalTokens { get; init; }

    public string Currency => PuddingPlatform.Services.TokenCostService.LedgerCurrency;

    /// <summary>已计价行的金额合计，不含未计价行。</summary>
    public decimal PricedCost { get; init; }

    /// <summary>已计价调用数（<c>TotalCost &gt; 0</c>）。</summary>
    public int PricedCalls { get; init; }

    /// <summary>
    /// 未计价调用数（<c>TotalCost == 0</c> 但 <c>TotalTokens &gt; 0</c>）。
    /// <para>TotalTokens 为 0 的行不算未计价：那是没有可计量用量的失败请求，不是缺价。</para>
    /// </summary>
    public int UnpricedCalls { get; init; }
}

/// <summary>
/// 子代理单次运行的 HTTP 契约（camelCase 由 ASP.NET 默认序列化策略产出）。
/// <para>
/// <b>刻意不返回 <c>archive_path</c>：</b>那是本机绝对路径，界面用不上，
/// 而它在 admin 响应体里出现只会扩大信息面。需要看归档内容时应另开按 runId 读取的端点，
/// 由后端做路径边界校验，而不是让前端拿着路径自己去拼。
/// </para>
/// <para>
/// 时间列与 <see cref="SubAgentPoolEntryDto"/> 同一口径：原样透出库里的 ISO-8601 文本，
/// 不转 <see cref="DateTime"/> —— 诊断时恰恰需要看到「库里到底存的是什么」。
/// </para>
/// </summary>
public sealed class SubAgentRunDto
{
    /// <summary>运行 id（<c>run_yyyyMMdd_HHmmss_hex</c>）。</summary>
    public string RunId { get; init; } = string.Empty;

    /// <summary>运行状态；取值词表见 <c>SubAgentRunEntity.TerminalStatuses</c>。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>该次运行使用的 agent 模板 id。</summary>
    public string TemplateId { get; init; } = string.Empty;

    /// <summary>开始时间（ISO-8601 文本）。</summary>
    public string StartedAt { get; init; } = string.Empty;

    /// <summary>结束时间（ISO-8601 文本）；非终态为 null。</summary>
    public string? CompletedAt { get; init; }

    /// <summary>本次运行的 LLM 轮次数。</summary>
    public int TotalRounds { get; init; }

    /// <summary>本次运行的工具调用次数。</summary>
    public int TotalToolCalls { get; init; }

    /// <summary>本次运行总耗时（毫秒）。</summary>
    public long TotalDurationMs { get; init; }

    /// <summary>失败原因；成功为 null。</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 池容量上限的 HTTP 契约。
/// <para>
/// 只有一个字段是刻意的：多一个「已用数」就需要选口径（库计数 vs 内存计数），
/// 而两者在池未加载完时并不相等。界面上「已用」直接就是列表长度，
/// 没有第二个真源，也就不存在两个数字对不上的问题。
/// </para>
/// </summary>
public sealed class SubAgentPoolCapacityDto
{
    /// <summary>池内条目数上限；达到后新建会失败。</summary>
    public int Capacity { get; init; }
}
