# PuddingMemoryEngine CodeMAP
> 上级索引：[Source](../code_map.md) · L2 记忆存储和服务实现。

> 记忆引擎 | Library/Book/Chapter · FTS5 全文搜索 · 潜意识处理

## 核心引擎

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `MemoryEngine.cs` | 🔑 记忆引擎主入口（25KB） | `MemoryEngine` | — | — |
| `MemoryEntry.cs` | 记忆条目模型 | `MemoryScope`、`MemoryEntry` | — | — |
| `MemoryBoundaryService.cs` | 记忆边界服务 | `MemoryBoundaryService` | — | — |
| [记忆核心](../PuddingMemoryEngine.Core/code_map.md) | 书籍注册表、向量与记忆内容处理 | `BookRegistry` | — | — |
| `SessionMemoryStore.cs` | 会话级记忆存储（7KB） | `SessionMemoryStore` | — | — |
| `WorkspaceMemoryStore.cs` | 工作区级记忆存储（7KB） | `WorkspaceMemoryStore` | — | — |

## 存储层

- [会话存储](Data/ConversationMemory.cs) 在一次操作内保持同一上下文，导入、重读和条件提交共用会话。覆盖清单、摘要、代次推进和逐行标记在同一事务中完成。
- [索引来源](Data/MemoryIndexSource.cs) 读取待向量化章节和已有分块。组合快照、来源回查及分块写入位于 [Storage](Storage/)。
- [装配](Storage/MemoryStorageExtensions.cs) 提供独立使用的 `AddPuddingMemoryStorage`。产品 Host 单独装配记忆服务，共用 `AddConversationMemory`。
- [智能体记忆装配](Modules/AgentMemoryModule.cs) 注册会话记忆、记忆库、事实写入、召回与后台任务队列。

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Data/` | 数据访问层（`MemoryDbContext` + `init_memory.sql` 幂等建表 + additive 补列迁移） | — | — | — |
| `Entities/` | 实体定义：压缩覆盖清单 / ContextSegmentLedger 底座 / P0-5 快照（见下「关键语义」） | — | — | — |
| `Schema/` | Schema：建表/补列（覆盖清单、ContextSegments、CompositionSnapshots）（见下「关键语义」） | — | — | — |

**关键语义**

**`Entities/`**：实体定义（含 `CompactionCoverageManifestEntity` 压缩覆盖清单、`ContextSegmentEntity` ContextSegmentLedger 底座、`CompositionSnapshotEntity` P0-5 Composition 快照）

**`Schema/`**：数据库 Schema（`CompactionCoverageManifests` 表、`Sessions.CompactionGeneration` 列、`ContextSegments` 表、`CompositionSnapshots` 表（P0-5，复合主键 (SessionId, CompositionVersion)）、`CompositionSnapshots.ToolBindings`
 列（C01-B-3，工具定义身份 toolId+definitionHash，不存 schema 正文）、`Messages.ContextGeneration/CanonicalContentHash` 列）

## 服务

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Services/FactMemoryService.cs` | 事实记忆服务（23KB） | `MemoryFactStatus`、`FactFreshnessDecayKind`、`FactFreshnessStatus` | — | — |
| `Services/MemoryRecallService.cs` | 记忆召回服务（19KB） | `MemoryRecallService` | — | — |
| `Services/MemoryLibrarian.cs` | 记忆图书馆员 | `MemoryLibrarian` | — | — |
| `Services/SkillEvolutionDeduplicationService.cs` | 🔑 Skill 进化去重（26KB）；相似度与判据提为 public static（见下「关键语义」） | `SkillAdmissionActions`、`SkillAdmissionResult`、`SkillConsolidationResult` | — | — |
| `Services/SkillFamilyCapJudge.cs` | G4-D3 家族内上限判据：输出评审请求、零写盘（见下「关键语义」） | `SkillFamilyCapReview`、`SkillFamilyCapReviewReport`、`SkillFamilyCapJudge` | — | — |
| `Services/SkillKeywordOwnershipProbe.cs` | 🆕 G4-D4 关键词归属**只读**事实探针：每个关键词的**全部**竞争者（不止第一个）+ 共享关键词数 / 被挤掉次数（须与 G1 报告逐数一致） | `SkillKeywordSubject`、`SkillKeywordOwnership`、`SkillKeywordOwnershipReport` | — | — |
| `Services/SkillKeywordOwnershipJudge.cs` | G4-D5 关键词归属裁决判据（归一谓词复用）（见下「关键语义」） | `SkillKeywordDisputeReason`、`KeywordDispositionOption` | — | — |
| `Services/SkillMergeEligibilityJudge.cs` | G4-D6 合并四条件判据（纯判定层，零 IO）（见下「关键语义」） | `SkillMergeCondition`、`SkillMergeEvidence`、`SkillMergePair` | — | — |
| [Services/LibraryImportantMemoryService.cs](Services/LibraryImportantMemoryService.cs) | 重要记忆和上下文按工作区与智能体共用馆藏星标，写入只修改专用摘要页 | `IImportantMemoryService` | — | — |
| [Services/MemoryCatalog.cs](Services/MemoryCatalog.cs) | 自动编目、分卷编号、来源归档与索引 | [本地提取规则](../PuddingMemoryEngine.Core/Services/CatalogEntry.cs) | — | — |
| [Services/AutoDreamService.cs](Services/AutoDreamService.cs) | 智能体范围内生成有据可查的操作，[自动执行与全库扫描](Services/AutoDreamService.Execution.cs)，持久化运行轨迹 | [变更记录](Data/DreamLedger.cs) | — | — |
| `Services/SubconsciousOrchestrator.cs` | 潜意识编排（75KB，核心）；G7 起 SkillCurateAsync 过门禁（见下「关键语义」） | `SubconsciousOrchestrator`、`RecallDiagnostics` | — | — |
| `Services/SkillPortfolioAdmissionJudge.cs` | G3 规则层：组合预算判定器（纯函数，fail-closed）（见下「关键语义」） | `SkillPortfolioInput`、`SkillPortfolioAdmissionJudge` | — | — |
| `Services/SkillPortfolioAdmissionExecutor.cs` | G3 副作用层：置换先禁用后物化，可回滚（见下「关键语义」） | `SkillPortfolioExecutionOutcome`、`SkillPortfolioAdmissionExecutor` | — | — |
| `Services/SkillCurationGate.cs` | G7 提炼契约门禁（纯判定层，零 IO / LLM）（见下「关键语义」） | `SkillCurationSkillSnapshot`、`SkillCurationRequest`、`SkillCurationCriterionResult` | — | — |
| `Services/SubconsciousJobQueue.cs` | 潜意识任务队列（~29KB）；schedule_skip 窗口聚合（见下「关键语义」） | `SubconsciousJobQueue` | — | — |

**关键语义**

**`Services/SkillEvolutionDeduplicationService.cs`**：🔑 Skill 进化去重（26KB）。🆕 G4-D6b 起 `CalculateTextSimilarity` 与 `IsDeterministicallyEligible` 为 **`public static`**（原私有实现**原样提为公有、行为逐字不变** ⇒ 合并判据与既有闸门共享同一份口径，⛔ 不得另写第二套）；`ExtractSourceSessions` 供 C1/C2 复用

**`Services/SkillFamilyCapJudge.cs`**：🆕 G4-D3 家族内上限判据：输入 = 分簇 + `PerFamilyCap`；输出 = 超限家族 + **评审请求**（**零写盘**：超限后果只有评审请求，⛔ 不得在超限分支禁用/删除技能）

**`Services/SkillKeywordOwnershipJudge.cs`**：🆕 G4-D5 归属**裁决**判据：冲突 ⇒ 待裁决 + reason code（⛔ 默认**不得**是先到先得，也不得是后来者一律拒绝）；归一谓词复用 `Skills/Retrieval/SkillKeywordNormalization`

**`Services/SkillMergeEligibilityJudge.cs`**：🆕 G4-D6 合并**四条件**判据（纯判定层：零 IO）：同族 / 关键词重叠 / 程序性文本相似度 ≥ 策略阈值 / 证据可归并；`SkillMergeVerdict.IsEligible` **派生自** `FailedConditions`（⛔ 不单独存储 ⇒ 不会自相矛盾）；畸形事实 fail-closed（自配对/重复配对/空字段/非有限相似度/空白关键词一律抛，⛔ 不静默跳过）。
C2 用 `SkillKeywordNormalization.KeywordComparer`（D6c）。用例：`PuddingMemoryEngineTests/SkillMergeEligibilityJudgeTests.cs`；真实语料探针：`PuddingRuntimeTests/Services/SkillMergeEligibilityRealIndexProbeTests.cs`

**`Services/SubconsciousOrchestrator.cs`**：潜意识编排（75KB，核心）；🆕 G7 起 `SkillCurateAsync` 把 `ISkillDistillationSource` 产物逐条过 `SkillCurationGate`，三计数（products/shadow/rejected）写入 `SkillCurationReport`，且**零写盘**（未注入 source/policy ⇒ 恒定 0/0/0）

**`Services/SkillPortfolioAdmissionJudge.cs`**：🆕 G3 规则层：组合预算判定器（**纯函数**）。判定序 fail-closed；**no-upgrade**（非 create 永不变 create）；冷启动 Defer 禁 Displace；阈值全来自策略对象

**`Services/SkillPortfolioAdmissionExecutor.cs`**：🆕 G3 副作用层：置换 = 先禁用“价值最低者”（**禁用而非删除 ⇒ 可回滚**）再物化候选；候选建不出来 ⇒ 回滚恢复；merge/skip/defer **零写盘**；无置换目标 ⇒ fail-closed defer 且零写盘

**`Services/SkillCurationGate.cs`**：🆕 G7 提炼契约门禁（**纯判定层**：零 IO / 零 LLM / 零裸阈值，阈值全来自 `SkillCurationPolicy`）：C1 证据不丢；C2 一般性不降（口径 = **max(单个被取代者的 `source-session:` 去重数)**，**不是并集**）；C3 关键词唯一（判定域**排除本次被取代者**，否则合并自身关键词必交集 ⇒ 静默过度阻断）；C4 价值不降（复用 
G3 `SkillScoreSnapshot` 两态，`Unavailable` **不得**当 0）；C5 可回滚（`Apply` 缺 `RollbackHandle` ⇒ 构造期拒绝）。理由码 10 条 + 降级码 3 条（`curation:*` / `cold_start:*` / `score_scale_mismatch:*`，见 
`SkillCurationGate.cs:126-162`）。⚠️ 本层**无写盘职权**（落点属 L3-b）；用例见 `PuddingMemoryEngineTests/SkillCurationGateTests.cs`

**`Services/SubconsciousJobQueue.cs`**：潜意识任务队列（~29KB）；schedule_skip 按 (workspace, 5 分钟窗口) 内存聚合，窗口滚动时只写一条 `subconscious_job.schedule_skip.summary`（telemetry 为唯一 authoritative owner，不再逐事件双写 activity+metric）；明细仅保留派发/错误/状态变化。可控时钟 TimeProvider 
可注入

目标演进：保留持久 Job 的 lease/retry/dead-letter，把 Pre-Compaction Flush、后台提取、Auto-Dream、经验转 Skill、Skill Self-Improvement 拆为事件驱动 learning stage plugins；统一经过 signal → candidate → immutable proposal → evaluation 
→ approval/canary → activation → monitoring/rollback，详见 `Docs/19_references/deepseek_harness/deepseek-harness-pi-plugin-hook-event-architecture-2026-08-14.md`。

## 基础设施

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Infrastructure/` | 基础设施（索引、存储实现） | — | — | — |

## 测试

`../../Tests/Pudding.RuntimePlatform.Tests/PuddingMemoryEngine/` — Library/Book/Chapter、FTS5、Skill 进化去重、ContextSegmentLedger（21/21 ✅）
`../PuddingMemoryEngineBenchmarks/` — BenchmarkDotNet 基准测试
