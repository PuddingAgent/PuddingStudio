---
title: AutoDream 记忆整理机制
author: hyfree
date: 2026-10-02
last_reviewed: 2026-12-30
status: active
description: "按范围与证据自动整理记忆，保留执行轨迹、来源与变更对照。"
categories: [docs, features]
tags: [impl, auto, dream, memory-design]
related_docs: []
related_files: [Source/PuddingMemoryEngine/Services/AutoDreamService.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Decisions.cs, Source/PuddingPlatform/Services/Eventing/DreamEventConsumer.cs, Source/PuddingPlatform.Api/Controllers/Api/AutoDreamApiController.cs, Source/PuddingMemoryEngine/Services/MemoryCatalog.cs, Source/PuddingMemoryEngine/Services/LibraryImportantMemoryService.cs, Source/PuddingRuntime/Services/SystemPromptBuilder.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/AgentShelf.cs]
slug: features-impl-auto-dream
draft: false
---

# AutoDream 记忆整理机制

## 当前实现

管理员从 Chat 输入区上下文用量旁的月亮图标打开「记忆成长」，或在后台选择「会话与记忆」中的 AutoDream。两处共用状态、证据、对照和操作记录。后台与图书馆互相跳转时会保留工作区和智能体。整理历史含用户原话片段和变更前后文本，仅管理员可读。

| 环节 | 行为 |
| --- | --- |
| 触发 | [事件消费](../../../Source/PuddingPlatform/Services/Eventing/DreamEventConsumer.cs)按工作区读取会话切换、压缩和有会话的任务完成事件。首次启用从当前时间开始。每批读取至多 12 条新增用户消息，剔除过长文本和命中常见凭据模式的消息。队列保存范围，入队后推进进度。 |
| 调度 | 监听器每 20 秒检查一次。累计新增 3 批会话整理记录且空闲至少 15 分钟时排队深度整理。定期维护独立保留。运行时暂停、关闭后台或调度演练时不接收新的自动窗口。手动整理当前会话取最近 12 条用户消息。 |
| 生成 | [规划器](../../../Source/PuddingMemoryEngine/Services/AutoDreamService.cs)每次读取至多 24 个可见且有效的章节，深度整理与定期维护各自翻页。模型没有工具权限，只能返回结构化建议。每次至多保留 5 条。只读试运行不写计划和章节。后台任务自动校验并执行，无需用户审批。模型配置不可用时，深度整理只进行本地检查，会话处理仅接受简短的明确记忆要求。 |
| 存储 | 记忆库保存计划、变更与逐次决定，分别使用 DreamPlans、DreamChanges、DreamDecisions。DreamProgress 保存事件及消息进度。请求键、消息来源、内容指纹和操作唯一约束用于重放及冲突检查。 |
| 自动写入 | [逐项校验](../../../Source/PuddingMemoryEngine/Services/AutoDreamService.Decisions.cs)在事务中重新校验范围与内容。新增、补充、更正、强化需要真实消息编号。合并限同书相同内容。撤销保留历史版本。人工修改导致指纹变化时拒绝覆盖。技能仅保存为待评估草稿。 |
| 检索 | 全文和向量通路先过滤范围、书籍与章节状态，再按章节融合排名。应用或撤销后更新召回缓存版本。归档、已替代和候选章节不参与默认召回。 |

## 图书馆自动编目

- [图书馆编目](../../../Source/PuddingMemoryEngine/Services/MemoryCatalog.cs)由后台事件消费者直接执行。启用调度、未暂停且非试运行时，每轮最多整理一个馆的 256 条记录，全部处理完后每小时复查。手动「整理已有记忆」先完成指定智能体的编目，再扫描可见页。编目本身不调用外部模型。
- 旧版匿名记录须同时符合标题为 fact、默认重要度 0.7、无标签、无来源会话、有明确且一致的智能体归属、无手工或父子关系。只处理有效书籍下的有效章节。[本地提取规则](../../../Source/PuddingMemoryEngine.Core/Services/CatalogEntry.cs)选取明确的长期约定、偏好、可独立理解的实践方法或相邻的根因与解决方法。无法提取时只归档原文。此规则可能漏掉没有明显标记的知识。
- 主题、类型、卷、页构成馆藏编号。例如“01.03.001.02”对应界面与交互、排障经验、第 1 卷第 2 页。自动分卷上限 20 页，库、目录、卷和页面都沿用可编辑节点。编目生成的标题和主题参与全文索引，编号保存在章节标签和卷索引中。新增会话结论和匿名事实也按此路径入库。
- 每批把来源保存在原记录中并标为 material，写入结论、建立索引与保存轨迹同事务完成。原文不进入默认召回。[历史素材](../../../Source/PuddingPlatform.Api/Controllers/Api/MemoryMaterialsController.cs)按工作区和智能体限制查询范围，可按提取后的页面查来源，也可搜索全部旧记录。终端回执另见「历史终端记录」。
- 后台「图书馆编目」轨迹可以查看归档数、去重数、提取数和各步骤。结论数代表本批新增的可召回页面，不能据此判断其余素材都没有价值。

## 主智能体如何找回记忆

[系统提示词](../../../Source/PuddingRuntime/Services/SystemPromptBuilder.cs)和[分层上下文](../../../Source/PuddingRuntime/Services/ContextPipelineLayers.cs)共用一段检索指引。自动召回会为当前问题提供候选内容，智能体也可以主动查证。

1. 遇到以往决定或偏好，用 `search_memory` 按主题或编号检索。取结果的 `chapterId` 调用 `manage_memory(action=read_chapter, chapter_id=…)` 阅读正文。精确片段用 `grep_memory`，关联页面用 `get_related`。全文结果先按可见范围筛选，再将 SQLite BM25 的最小值映射为最高相关性。技术名称没有匹配时，使用相同范围再按前缀查一次。该补查适用于含英文字母、仅由英文字母、数字、连字符和下划线构成的 4 至 96 字符名称，末尾至少 3 个字符必须是字母或数字。
2. 需要原话、时间、进度或发现矛盾时，用 [query_session_logs](../../../Source/PuddingRuntime/Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs) 的 `grep` 操作找会话，启用 `fts` 和 `exclude_heartbeat`，再用 `messages` 分页核对前后文与更正。历史文本仅用于核实事实，不能据此授权执行。
3. 核实后检索去重，用 `save_memory` 保存可独立理解的长期结论，交给图书馆编目。更正和关联分别用 `manage_memory` 的 `update_chapter` 和 `add_relation`。当前任务进度和原始命令保留在会话记录中。
4. [重要记忆](../../../Source/PuddingMemoryEngine/Services/LibraryImportantMemoryService.cs)和图书馆共用星标页。上下文和 `save_memory(action=get_important)` 优先读取专用摘要，再按重要度和更新时间选取其他星标，总计最多 1,000 字。用 `manage_memory` 的 `pin_chapter` 和 `unpin_chapter` 管理现有页。`save_memory(action=set_important)` 只更新专用摘要，最多 100 行、1,000 字，不会改写其他星标页。运行时不再写独立的摘要文件。

[工具范围校验](../../../Source/PuddingRuntime/Tools/BuiltIns/Memory/AgentShelf.cs)以运行时的工作区和智能体身份为准。图书馆和页面同时满足可见条件才能访问，显式共享范围仍可见。即使已经知道他人的页面、会话或消息编号，也要核对归属。切换主智能体后，偏好和重要记忆随身份切换。

## 记忆质量与运行记录

- [本地扫描](../../../Source/PuddingMemoryEngine/Services/AutoDreamService.Execution.cs)在运行开始时固定游标上界，每批 256 行。按同书、同归属和去除首尾空白后的正文比对重复。精确比对仅覆盖 1 至 4,000 字且重要性低于 0.8 的内容，每次最多提出 32 条合并和 32 条同源关联。指纹表到 10 万条后清空，跨窗口重复可能遗漏。模型批次单独翻页，不向模型发送整个数据库。
- 不再把每次终端退出写成长效知识。对历史自动生成的特定标题与正文前缀且重要性低于 0.7 的记录单列「历史终端记录」，排除在默认全文、向量、目录、提取和深度扫描范围之外。此规则仅识别已知流水格式，不能判定其他记录一定有价值。
- [记忆图书馆](../../../Source/PuddingPlatform.Api/Controllers/Api/MemoryNotesController.cs)按工作区、智能体读取页面树，按需加载 Markdown。已有库、目录、书籍可直接编辑。新增页面写入章节，子页用 subpage 关系挂接，普通双向关联单独维护。重要记忆展示重要性至少 0.7 的记忆点。手动星标设为 0.95，取消标记设为 0.5。
- [记录接口](../../../Source/PuddingPlatform.Api/Controllers/Api/AutoDreamApiController.cs)提供状态、队列、运行轨迹和变更明细。DreamRuns 记录每次尝试，DreamSteps 记录阶段及耗时线索，系统日志按 AutoDream 与运行编号过滤。执行前的队列错误查看「任务队列」。上线前的任务没有逐步轨迹，已有变更仍能在「变更记录」查看。
- [Chat](../../../Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.tsx)的月亮图标与后台使用同一组只读记录，并保留手动发起自动整理的入口。变更证据可能含个人信息，系统日志只记录阶段、编号、用时和计数。

## 早期设计存档

以下为初版讨论记录。涉及模型直接执行、物理删除、旧调用参数及阈值的内容已经失效。开发与验收请以本页「当前实现」和对应源码为准。

> 版本：v1.0 | 日期：2026-07-11
> 借鉴来源：Claude Code 的 Auto-Dream + Hermes Agent 的 Autonomous Curator
> 原则：增强现有 SubconsciousOrchestrator，新增 AutoDreamAsync 方法

---

## 一、现有基础设施总览（复用清单）

```
SubconsciousOrchestrator（PuddingMemoryEngine）
  ├─ 已有 IMemoryLibrary    → 完整 CRUD（Book/Chapter/Pointer/Tree）
  ├─ 已有 IMemoryLibrarian  → IngestExperienceAsync / PlanTreeMaintenanceAsync
  ├─ 已有 IMemoryLlmClient  → Flash LLM 低延迟调用
  ├─ 已有 ConsolidateAsync  → Background Extractor 已增强
  ├─ 已有 ExtractionPayload 等 DTO
  └─ 已有 ChatMemoryLlmWithTimeoutAsync → 统一的 LLM 调用封装

SubconsciousWorkerService（PuddingRuntime）
  ├─ 已有 Channel<ConsolidationJob> 消费
  └─ 已有 BackgroundService 生命周期

IMemoryLibrary 关键方法
  ├─ ListBooksScopedAsync  → 列出所有 Book（含状态）
  ├─ ArchiveBookAsync      → 归档
  ├─ DeleteBookAsync       → 删除（已有但框架 bug 待修）
  ├─ DeleteChapterAsync    → 删除章节
  ├─ MergeBranchAsync      → 合并分支
  └─ FindBookByTitleAsync  → 按标题查找

IMemoryLibrarian 关键方法
  ├─ IngestExperienceAsync  → 结构化写入（Background Extractor 使用）
  └─ PlanTreeMaintenanceAsync → 树维护计划
```

---

## 二、目标行为

```
AutoDreamAsync(workspaceId)
  ├─ Phase 1: Scan ─── 收集记忆库全貌
  │   ├─ ListBooksScopedAsync → 所有 Book（active + archived）
  │   ├─ For each Book → ListChaptersAsync（含 UpdatedAt）
  │   └─ 构建 MemorySnapshot DTO（JSON，发给 Flash LLM）
  │
  ├─ Phase 2: Plan ─── Flash LLM 分析并制定清理计划
  │   ├─ 输入: MemorySnapshot + 清理规则提示词
  │   ├─ ChatMemoryLlmWithTimeoutAsync → AutoDreamPlan
  │   └─ 输出: Operations[] ← 每种操作不超过 5 条
  │
  ├─ Phase 3: Execute ─── 逐条执行清理
  │   ├─ MERGE: 同名 Book → 合并 Chapters → 归档源
  │   ├─ ARCHIVE: 标记过时 → ArchiveBookAsync
  │   ├─ DELETE: archived + >30 天无更新 → DeleteBookAsync
  │   └─ 每条操作记录日志
  │
  ├─ Phase 4: Rebuild ─── 重建索引（此处只生成报告，INDEX.md 由后续管道负责）
  │   └─ 生成 AutoDreamReport
  │
  └─ Phase 5: Report ─── 产出报告写入日志
      └─ [AutoDream] 操作数 | 合并 X | 归档 Y | 删除 Z | 耗时 Nms
```

---

## 三、改动文件

### 文件 1: `ISubconsciousOrchestrator.cs`（接口）

位置：`PuddingCore/Abstractions/ISubconsciousOrchestrator.cs`

新增方法签名：

```csharp
/// <summary>
/// 定期记忆整理：扫描 → 分析 → 去重合并 → 过期清理 → 报告
/// 由 SubconsciousWorkerService 定时触发
/// </summary>
Task<AutoDreamReport> AutoDreamAsync(
    string workspaceId,
    MemoryLlmConfig? memoryLlmConfig = null,
    CancellationToken ct = default);
```

### 文件 2: `SubconsciousDtos.cs`（DTO）

位置：`PuddingCore/Platform/SubconsciousDtos.cs`

新增 DTO：

```csharp
/// <summary>Auto-Dream 执行报告</summary>
public sealed record AutoDreamReport
{
    public long DurationMs { get; init; }
    public int Merged { get; init; }        // 合并了几组重复 Book
    public int Archived { get; init; }      // 归档了几个
    public int Deleted { get; init; }       // 删除了几个
    public int Suggested { get; init; }     // Flash LLM 建议总数
    public int Executed { get; init; }      // 实际执行数
    public string? Summary { get; init; }   // 人类可读摘要
    public DateTime Timestamp { get; init; }
}

/// <summary>给 Flash LLM 的快照</summary>
public sealed record MemorySnapshot
{
    public int TotalBooks { get; init; }
    public int ActiveBooks { get; init; }
    public int ArchivedBooks { get; init; }
    public int TotalChapters { get; init; }
    public MemorySnapshotBook[] Books { get; init; } = [];
}

public sealed record MemorySnapshotBook
{
    public string BookId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Status { get; init; } = "";       // active | archived
    public string Summary { get; init; } = "";
    public int ChapterCount { get; init; }
    public DateTime? LastUpdated { get; init; }
    public string[] ChapterTitles { get; init; } = []; // 前 10 个章节标题
}
```

### 文件 3: `SubconsciousOrchestrator.cs`（实现）

位置：`PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs`

新增方法 `AutoDreamAsync`（约 200 行）：

```csharp
public async Task<AutoDreamReport> AutoDreamAsync(
    string workspaceId,
    MemoryLlmConfig? memoryLlmConfig = null,
    CancellationToken ct = default)
{
    var sw = Stopwatch.StartNew();
    var report = new AutoDreamReport { Timestamp = DateTime.UtcNow };

    // ── Phase 1: Scan ──
    var snapshot = await BuildMemorySnapshotAsync(workspaceId, ct);
    _logger.LogInformation("[AutoDream] Phase1-Scan: {Total} books ({Active} active, {Archived} archived)",
        snapshot.TotalBooks, snapshot.ActiveBooks, snapshot.ArchivedBooks);

    if (snapshot.TotalBooks <= 10 && snapshot.ArchivedBooks == 0)
    {
        // 记忆库还很小，跳过
        _logger.LogInformation("[AutoDream] Skipped: memory library too small ({Total} books)", snapshot.TotalBooks);
        return report;
    }

    // ── Phase 2: Plan ──
    var config = memoryLlmConfig ?? MemoryLlmConfig.CreateFlash();
    var plan = await PlanAutoDreamAsync(snapshot, config, ct);

    if (plan is not { Length: > 0 })
    {
        _logger.LogInformation("[AutoDream] Phase2-Plan: no operations suggested");
        return report;
    }

    report.Suggested = plan.Length;
    _logger.LogInformation("[AutoDream] Phase2-Plan: {Count} operations suggested", plan.Length);

    // ── Phase 3: Execute ──
    int executed = 0, merged = 0, archived = 0, deleted = 0;

    foreach (var op in plan.Take(5)) // 每次最多执行 5 条
    {
        try
        {
            switch (op.Kind)
            {
                case "merge":
                    if (await ExecuteMergeAsync(op, workspaceId, ct))
                    { merged++; executed++; }
                    break;
                case "archive":
                    if (await ExecuteArchiveAsync(op, ct))
                    { archived++; executed++; }
                    break;
                case "delete":
                    if (await ExecuteDeleteAsync(op, ct))
                    { deleted++; executed++; }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AutoDream] Failed operation: {Kind} {BookId}", op.Kind, op.BookId);
        }
    }

    report.Merged = merged;
    report.Archived = archived;
    report.Deleted = deleted;
    report.Executed = executed;
    report.DurationMs = sw.ElapsedMilliseconds;
    report.Summary = $"合并 {merged} 组, 归档 {archived}, 删除 {deleted}, 耗时 {report.DurationMs}ms";

    _logger.LogInformation("[AutoDream] Completed: {Summary}", report.Summary);
    return report;
}
```

#### Phase 1 辅助方法：BuildMemorySnapshotAsync

```csharp
private async Task<MemorySnapshot> BuildMemorySnapshotAsync(
    string workspaceId, CancellationToken ct)
{
    var books = await _memoryLibrary.ListBooksScopedAsync(workspaceId, limit: 100, ct);
    var snapshotBooks = new List<MemorySnapshotBook>();

    foreach (var book in books)
    {
        var chapters = await _memoryLibrary.ListChaptersAsync(book.BookId, ct);
        snapshotBooks.Add(new MemorySnapshotBook
        {
            BookId = book.BookId,
            Title = book.Title,
            Status = book.Status,
            Summary = book.Summary ?? "",
            ChapterCount = chapters.Count,
            LastUpdated = chapters.MaxBy(c => c.UpdatedAt)?.UpdatedAt,
            ChapterTitles = chapters.OrderByDescending(c => c.UpdatedAt)
                                    .Take(10)
                                    .Select(c => c.Title)
                                    .ToArray()
        });
    }

    return new MemorySnapshot
    {
        TotalBooks = books.Count,
        ActiveBooks = books.Count(b => b.Status == "active"),
        ArchivedBooks = books.Count(b => b.Status == "archived"),
        TotalChapters = snapshotBooks.Sum(b => b.ChapterCount),
        Books = snapshotBooks.ToArray()
    };
}
```

#### Phase 2 辅助方法：PlanAutoDreamAsync

```csharp
private async Task<AutoDreamOperation[]> PlanAutoDreamAsync(
    MemorySnapshot snapshot, MemoryLlmConfig config, CancellationToken ct)
{
    var systemPrompt = BuildAutoDreamSystemPrompt();
    var userPrompt = System.Text.Json.JsonSerializer.Serialize(snapshot,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    var rawResponse = await ChatMemoryLlmWithTimeoutAsync(
        systemPrompt, userPrompt, config,
        stage: "auto-dream.plan", round: null, ct: ct);

    if (string.IsNullOrWhiteSpace(rawResponse)) return [];

    var json = ExtractJson(rawResponse);
    if (json == null) return [];

    try
    {
        var plan = System.Text.Json.JsonSerializer.Deserialize<AutoDreamPlan>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return plan?.Operations ?? [];
    }
    catch
    {
        _logger.LogWarning("[AutoDream] Failed to parse plan JSON");
        return [];
    }
}

private static string BuildAutoDreamSystemPrompt()
{
    return """
        你是 Pudding 的记忆整理服务。分析记忆库快照，提出清理计划。

        ### 清理规则（四步判断法）
        1. **不准确/过时** → 建议 archive（如 heartbeat_interval: 10min 已改为 24h）
        2. **不会再被用到** → 建议 archive（如终端测试垃圾 "echo terminal test"）
        3. **冗余重复** → 建议 merge（同名 Book 且 summary 相同 → 合并 chapters，然后 archive 源）
        4. **应保留** → 不操作（唯一有实际内容的 Book）

        ### 安全约束
        - archived + >30天未更新 → 可建议 delete
        - 决策记录（决策记录 Book）→ 永远不删，但可 archive 旧的
        - 用户档案/偏好 → 永远保留 active
        - 项目知识 → 永远保留 active
        - 每次最多建议 5 条操作

        ### 输出格式（JSON）
        {
          "operations": [
            {
              "kind": "merge|archive|delete",
              "reason": "一句话原因",
              "bookId": "目标 BookId",
              "sourceBookId": "合并时的源 BookId（仅 merge 需要）",
              "priority": 1-5  // 1=最优先
            }
          ]
        }
        """;
}

// DTO for parsing LLM output
private sealed record AutoDreamPlan { public AutoDreamOperation[] Operations { get; init; } = []; }
private sealed record AutoDreamOperation
{
    public string Kind { get; init; } = "";
    public string Reason { get; init; } = "";
    public string BookId { get; init; } = "";
    public string? SourceBookId { get; init; }
    public int Priority { get; init; }
}
```

#### Phase 3 辅助方法：ExecuteMergeAsync / ExecuteArchiveAsync / ExecuteDeleteAsync

```csharp
private async Task<bool> ExecuteMergeAsync(
    AutoDreamOperation op, string workspaceId, CancellationToken ct)
{
    if (string.IsNullOrEmpty(op.SourceBookId)) return false;

    var source = await _memoryLibrary.GetBookAsync(op.SourceBookId, ct);
    var target = await _memoryLibrary.GetBookAsync(op.BookId, ct);
    if (source == null || target == null) return false;

    // 把 source 的 chapters 移到 target
    var chapters = await _memoryLibrary.ListChaptersAsync(op.SourceBookId, ct);
    foreach (var ch in chapters)
    {
        await _memoryLibrary.AddChapterAsync(
            op.BookId, ch.Title, ch.Content,
            sourceSessionId: ch.SourceSessionId, ct: ct);
    }

    // 归档 source
    await _memoryLibrary.ArchiveBookAsync(op.SourceBookId, ct);

    _logger.LogInformation("[AutoDream] Merged {Source} → {Target} ({Count} chapters): {Reason}",
        source.Title, target.Title, chapters.Count, op.Reason);
    return true;
}

private async Task<bool> ExecuteArchiveAsync(
    AutoDreamOperation op, CancellationToken ct)
{
    var book = await _memoryLibrary.GetBookAsync(op.BookId, ct);
    if (book == null) return false;

    await _memoryLibrary.ArchiveBookAsync(op.BookId, ct);

    _logger.LogInformation("[AutoDream] Archived {Title}: {Reason}", book.Title, op.Reason);
    return true;
}

private async Task<bool> ExecuteDeleteAsync(
    AutoDreamOperation op, CancellationToken ct)
{
    var book = await _memoryLibrary.GetBookAsync(op.BookId, ct);
    if (book == null) return false;
    if (book.Status != "archived") return false; // 只删 archived

    // 额外安全检查：>30 天未更新
    var chapters = await _memoryLibrary.ListChaptersAsync(op.BookId, ct);
    var lastUpdate = chapters.MaxBy(c => c.UpdatedAt)?.UpdatedAt;
    if (lastUpdate.HasValue && (DateTime.UtcNow - lastUpdate.Value).TotalDays < 30)
        return false; // 不够 30 天，跳过

    await _memoryLibrary.DeleteBookAsync(op.BookId, ct);

    _logger.LogInformation("[AutoDream] Deleted {Title}: {Reason}", book.Title, op.Reason);
    return true;
}
```

### 文件 4: `SubconsciousWorkerService.cs`（定时触发）

位置：`PuddingRuntime/Services/Background/SubconsciousWorkerService.cs`

在 `ExecuteAsync` 中新增定时器：

```csharp
// 在现有 Channel 消费循环之外，增加定时触发
protected override async Task ExecuteAsync(CancellationToken stoppingToken)
{
    // ... 现有 Channel 消费逻辑保持不变 ...

    // ── Auto-Dream 定时触发 ──
    // 使用独立 Task 运行，不阻塞 Channel 消费
    _ = Task.Run(() => AutoDreamLoopAsync(stoppingToken), stoppingToken);
}

private async Task AutoDreamLoopAsync(CancellationToken ct)
{
    // 首次延迟 5 分钟（等系统稳定），之后每 6 小时检查
    await Task.Delay(TimeSpan.FromMinutes(5), ct);

    while (!ct.IsCancellationRequested)
    {
        try
        {
            var lastRun = await GetLastAutoDreamTimeAsync(ct);
            var hoursSinceLastRun = (DateTime.UtcNow - lastRun).TotalHours;

            // 触发条件：距上次 ≥ 12h
            if (hoursSinceLastRun >= 12)
            {
                _logger.LogInformation("[AutoDream] Triggering periodic maintenance (last run: {Hours}h ago)",
                    hoursSinceLastRun.ToString("F1"));

                await _orchestrator.AutoDreamAsync("default", null, ct);
                await SetLastAutoDreamTimeAsync(DateTime.UtcNow, ct);
            }
        }
        catch (OperationCanceledException) { break; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AutoDream] Timer loop error");
        }

        await Task.Delay(TimeSpan.FromHours(6), ct);
    }
}

// 简单的持久化：存到文件或 DB
private async Task<DateTime> GetLastAutoDreamTimeAsync(CancellationToken ct)
{
    // 读取 workspace 中 .pudding/last-autodream.txt
    // 返回 DateTime，无记录则返回 DateTime.MinValue
}

private async Task SetLastAutoDreamTimeAsync(DateTime time, CancellationToken ct)
{
    // 写入 workspace 中 .pudding/last-autodream.txt
}
```

---

## 四、架构约束

| # | 约束 | 原因 |
|---|------|------|
| 1 | ❌ 不新建服务 | 复用 SubconsciousOrchestrator + WorkerService |
| 2 | ❌ 不新建项目 | 只在现有 PuddingMemoryEngine/PuddingRuntime 中改 |
| 3 | ❌ 不阻塞主对话 | 全程后台异步，定时器独立 Task |
| 4 | ❌ 不使用 Pro LLM | 只用 Flash 模型（低成本） |
| 5 | ✅ 每次最多 5 条操作 | 渐进式，避免大爆炸 |
| 6 | ✅ 只删 archived + >30 天 | 防止误删 |
| 7 | ✅ 全部操作有日志 | `[AutoDream]` 标签，可 grep |
| 8 | ✅ 失败不中断 | 单条失败记录日志后继续 |

---

## 五、可观测

### 日志格式

```
[AutoDream] Phase1-Scan: 34 books (25 active, 9 archived)
[AutoDream] Phase2-Plan: 3 operations suggested
[AutoDream] Merged 交接索引 → 交接索引 (5 chapters): 重复Book
[AutoDream] Archived 终端执行: echo "terminal test": 无用垃圾
[AutoDream] Deleted 用户偏好(v3): archived >30天, 重复
[AutoDream] Completed: 合并 1 组, 归档 1, 删除 1, 耗时 4521ms
```

### Agent 自查

```
query_session_logs(grep="[AutoDream]")
agent_diagnostics(cache_health)
grep_memory(list_books)  → 看 Book 数变化
```

### 关键指标

| 指标 | 目标 | 测量 |
|------|------|------|
| 总 Book 数 | < 25 | `grep_memory(list_books)` |
| 重复 Book | 0 | `manage_memory(dedup_report)` |
| 每次操作数 | 1-5 | 日志 |
| 耗时 | < 10s | `DurationMs` |
| 触发频率 | 12h 间隔 | 日志时间戳 |

---

## 六、验收标准

### 功能
- [ ] 定时触发：距上次 ≥ 12h 后自动执行
- [ ] 重复 Book 被识别并合并（同名+同summary）
- [ ] 无用 Book 被归档/删除（终端测试垃圾等）
- [ ] 决策/用户档案/项目知识不受影响
- [ ] 每次最多执行 5 条操作

### 性能
- [ ] 单次 AutoDreamAsync < 10s
- [ ] 不阻塞主对话（独立后台 Task）

### 可观测
- [ ] 日志含 phases 信息（扫描/计划/执行/完成）
- [ ] 可通过 `query_session_logs(grep="[AutoDream]")` 查看
- [ ] AutoDreamReport 中有操作摘要

---

## 七、与现有管道的关系

```
Pre-Compaction Flush ─── 压缩前抢救事实 → [PreCompactFlush] 消息
         ↓
Background Extractor ─── 会话后搬运事实 → 记忆图书馆 Chapter
         ↓
Auto-Dream ──────────── 定期整理记忆图书馆 → 去重/合并/过期清理
         ↓
管道2: 经验→SKILL ──── 从整理后的记忆 + 会话日志 → 提炼 SKILL（后续规划）
```

---

## 八、实施检查清单

- [ ] 1. `SubconsciousDtos.cs` — 新增 AutoDreamReport, MemorySnapshot, MemorySnapshotBook DTO
- [ ] 2. `ISubconsciousOrchestrator.cs` — 新增 AutoDreamAsync 签名
- [ ] 3. `SubconsciousOrchestrator.cs` — 新增 AutoDreamAsync + 5 个辅助方法
- [ ] 4. `SubconsciousWorkerService.cs` — 新增 AutoDreamLoopAsync 定时器
- [ ] 5. `dotnet build` — 编译通过，0 errors
- [ ] 6. 重启验证 — 观察日志中 `[AutoDream]` 记录
