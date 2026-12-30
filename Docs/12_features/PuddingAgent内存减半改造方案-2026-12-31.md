---
title: PuddingAgent 内存减半改造方案
author: hyfree
date: 2026-12-31
last_reviewed: 2026-12-31
status: proposed
description: "以同负载专用工作集至少降低 50% 为验收目标，优先减少向量扫描分配和重复加载的工程，再按实测缩减会话、请求和数据库缓存。"
categories: [docs, features]
tags: [memory, runtime, retrieval, code-index, performance]
related_docs: [Docs/14_reports/Core内存口径与占用归因-2026-10-02.md, Docs/00_changelog/2026Year/12/2026-12-16-会话块向量召回按需保留正文.md, Docs/12_features/ADR-089-索引组件拆分设计-2026-09-23.md, Docs/10_conventions/组件化交付规程.md]
related_files: [Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine.Core/VectorSimilarity.cs, Source/PuddingMemoryEngine/Services/MemoryRecallService.cs, Source/PuddingCodeIndex/Services/CodeIndex/CodeSourceMaintenanceCoordinator.cs, Source/PuddingCodeIntelligence/CSharp/RoslynCSharpIndexer.cs, Source/PuddingRuntime/Services/ContextWindowManager.cs, Source/PuddingRuntime/Services/AgentExecution/TurnCompactionCoordinator.cs, Source/PuddingCore/Observability/LlmRequestCapture.cs, Source/PuddingPlatform.Persistence/Data/PlatformSqliteConnectionInterceptor.cs]
slug: features-puddingagent-memory-half-2026-12-31
draft: false
---

# PuddingAgent 内存减半改造方案

首先减少两种按数据规模增长的工作量。向量召回改成逐行借用数据并只取入围正文。后台 C# 校准只加载本批文件所属的工程和必要依赖。随后根据内存分类数据处理会话残留、请求复制和 SQLite 页缓存。每次只改变一个变量，以能通过验收的最小改动集交付。

## 1. 怎样才算减少 50%

主指标和任务管理器一致，按 PID 读取专用工作集，字节除以 1,048,576。观测区间为 12 月 30 日 22:26:03 至 22:34:40，同一 Core 共 192 点，间隔约 2–3 秒。P95 取升序第 183 点。旧样本用来定预算，正式基线须在当前源码、同配置和同数据下重跑。

| 指标 | 现场参考（MiB） | 建议上限（MiB） | 正式判据 |
|---|---:|---:|---|
| 负载结束后常驻 | 805.3 | 400 | 所有任务结束后第 5–10 分钟的中位数 |
| 长会话与索引交错 P95 | 1,397.0 | 579.6 | 覆盖整个固定回放窗口，另报每个场景 P95 |
| 采样峰值 | 1,428.1 | 714.0 | 以完整回放期间同频采样的最大值计算 |

805.3 是 22:35:06 的一次回落读数，距上一轮对话结束约 98 秒，不能当作稳态实测。579.6 是用户截图 1,159.2 的一半，作为额外的 P95 目标。每项须同时满足表中上限及 **候选值 ≤ 同场景基线 × 0.5**。三次配对回放均过线才宣称达标。记录每次的原值、差值和比例。

分别对 Core 单进程及 **Core 加本次业务启动的索引、MSBuild、语言提取等进程的同时刻专用工作集之和** 验收。基线和候选都计子进程，按 PID、启动时间与归属去重，先逐时刻求和再求分位数。另列 Desktop、WebView2 与 Guardian 的增量，防止转移成本。总工作集、私有提交、GC 已提交、活对象和累计分配分列，禁止相加或互相替代。

## 2. 先把峰值拆开

12 月 30 日截图文件在 22:25:36 生成，后续这轮 Roslyn 到 22:26:56 才打开工程。不能用它解释截图时刻。22:29:44 左右对话开始，恰逢索引收尾。22:31:44 至 22:31:52 又观察到一次没有新开工程的对话，专用工作集从 1,001.5 升至 1,316.0 MiB。当前证据能定位时间窗口，尚不能分摊各对象的常驻字节。

1. 在现有[宿主指标服务](../../Source/PuddingRuntime/Services/Diagnostics/HostMetricsService.cs)旁增加轻量的进程内采样器。用 `GC.GetGCMemoryInfo()` 记录最近一次 GC 的编号、代、堆大小、碎片、已提交与大对象堆大小。额外记录 `GC.GetTotalMemory(false)`、`GC.GetTotalAllocatedBytes(false)`、各代回收次数及私有提交。带上采样时间和 GC 编号，区分旧的回收快照与当前读数。避免每 250 ms 执行一次全机进程枚举。
2. 在历史加载、记忆召回、构造模型请求、索引打开工程、提取、提交和释放处写入阶段时间与规模计数。用只读 Hook 记录已有回合事件，组件内部用计数器。只留数字，不记录对话正文、请求体、向量或凭据。进程级分配差值只在串行对照中归因，异步方法不能用当前线程分配差值代表整段调用。
3. 进程外每 250 ms 采集专用工作集，内部计数每秒采一次。保留 15 分钟有界环形缓冲。每组用相同的离线模型响应、工具返回、固定维度向量和独立数据库副本。旧版和候选使用相同 Debug 或 Release、相同诊断开关，分别冷启动，预热后再计量。禁止在活动数据目录试跑。
4. 分别跑空载、只召回、只索引、只对话、对话与索引交错。单因素对照可替换召回与索引为预录的等价输出，正式验收全部开启。若空载已超 400 MiB，先看 SQLite 实际用量和长期引用，不指望只降低每轮分配就能达标。

## 3. 第一个补丁：消除逐行向量数组

**现有瓶颈。** [MemoryLibrary.SearchSessionChunksByVectorAsync](../../Source/PuddingMemoryEngine/Data/MemoryLibrary.cs) 已经使用有界优先队列，但循环中的 `(byte[])reader.GetValue(4)` 仍为每行分配数组。12 月 30 日 22:29:46、22:31:46、22:32:46 三次检索均出现取消，会话块扫描分别约 443、432、428 ms，最终该路返回 0 条。总召回约 500 ms，包含生成查询向量等环节，不能把全部时间记到扫描。

| 改造位置 | 具体改法 |
|---|---|
| [VectorSimilarity.cs](../../Source/PuddingMemoryEngine.Core/VectorSimilarity.cs) | 给 `CosineSimilarityFromBytes` 增加 `ReadOnlySpan<byte>` 入口，直接传给已有的 `MemoryMarshal.Cast<byte, float>` 和余弦计算，保留精度、维度处理及零向量行为。 |
| [MemoryLibrary.cs](../../Source/PuddingMemoryEngine/Data/MemoryLibrary.cs) | 把向量扫描提取到内部 SQLite 读取器。沿用当前已打开连接和绑定参数，在同一语句上用现有 SQLitePCLRaw 的 `sqlite3_step` 与 `sqlite3_column_blob` 同步计分。借用的字节只在当前行有效，计分完成后才能继续读列或移到下一行，禁止跨 await、入队或缓存。 |
| [MemoryRecallService.cs](../../Source/PuddingMemoryEngine/Services/MemoryRecallService.cs) | `SearchFactsByVectorAsync` 与 `MemoryLibrary.SearchChaptersByVectorAsync` 仍会把全部向量和正文装入列表。共用有界 Top-K，只保存主键、未舍入分数、原顺序。最终在同一读快照中批量取回 K 条正文，按入围顺序重排。 |
| [SubconsciousRecallPipeline.cs](../../Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs) | 维持现有超时策略，把预算到期、用户取消、无命中和真实故障分开统计。每行检查取消，区分 SQLite 正常结束和错误，在所有出口释放语句。不能以减少检索范围、吞掉取消或延长超时换取通过。 |

第一步只换向量读取方式，沿用原 SQL 与排序。第二步再拆正文读取，并核对查询计划。保留工作区、智能体、归档状态、覆盖过滤、缺失关联行、哈希兜底和同分稳定顺序。去掉正文列可能改变 SQLite 扫描顺序，须用对照数据验证相同分数的结果。

**独立可行性试验。** .NET 10 Release，Microsoft.Data.Sqlite.Core 10.0.9，SQLitePCLRaw 2.1.13，内存 SQLite 合成 12,000 行，每行 1,024 维 float32 和 800 字符正文。三路轮换，每路预热 3 次、计量 11 次。复用生产余弦算法，比较前 30 个 ID 和原始分数，包含并列分。计量仅覆盖向量读取、计分和入围，未包含生产联表、正文回填、网络或并发。

| 读取方式 | 每次托管分配中位数 | 耗时中位数 |
|---|---:|---:|
| 现有 GetValue | 47.15804 MiB | 24.07 ms |
| GetBytes 复用缓冲区 | 3.67192 MiB | 31.17 ms |
| SQLitePCLRaw 借用当前行 | 0.00383 MiB | 19.59 ms |

42 次 Top-30 的 ID 和分数均相同。这个数字说明可消除大部分**扫描分配**，不能用来预测进程常驻降幅。在 [SessionChunkVectorRecallTests](../../Tests/Pudding.RuntimePlatform.Tests/PuddingMemoryEngine/SessionChunkVectorRecallTests.cs) 增加全结果比对、取消后再查询、同分、空向量、隔离及大库测试。用真实文件库副本复测分配、扫描行数、取消率和首字延迟。

## 4. 第二个补丁：限制 Roslyn 工程加载规模

12 月 30 日一轮根目录校准有 215 个待处理项，10,868 个只需更新绑定，最终成功提取 2 项，212 项不适用，1 项失败。日志出现 108 次显式打开工程。12 月 31 日 00:00–07:08 的日志累计 1,098 次打开尝试，含测试工程 420 次、样例 100 次、外部工程 30 次。次数包含重复打开，不能视作不同的工程数量。

1. [DefaultCodeWorkspaceResolver.ResolveProject](../../Source/PuddingCodeIndex/Services/DefaultCodeWorkspaceResolver.cs) 已解析解决方案和工程列表。[CodeIndexMaintenanceService](../../Source/PuddingCodeIndex/Services/CodeIndex/CodeIndexMaintenanceService.cs) 的 `ApplySourceMaintenanceAsync` 和 `CalibrateViaSourceMaintenanceAsync` 只传工程列表。[CodeSourceMaintenanceCoordinator.ExtractAsync](../../Source/PuddingCodeIndex/Services/CodeIndex/CodeSourceMaintenanceCoordinator.cs) 又重建描述符。给 `CodeSourceMaintenanceRunOptions` 传完整描述符或显式传递 `SolutionPath`，在两处接线并断言范围一致。
2. 给 [RoslynCSharpIndexer.UpdateFilesAsync](../../Source/PuddingCodeIntelligence/CSharp/RoslynCSharpIndexer.cs) 单设增量工作区入口。先过滤非 C# 文件和只重绑项，再依据上次成功装载的项目文档映射求所属工程，打开这些工程和所需依赖。映射只存路径和指纹，不缓存 `Workspace`、`Compilation` 或语法树。使用 [ProjectOpenPlanner](../../Source/PuddingCodeIntelligence/CSharp/ProjectOpenPlanner.cs) 去重。**不能只补传解决方案路径就结束**，现有 [OpenWorkspaceAsync](../../Source/PuddingCodeIntelligence/CSharp/RoslynWorkspaceBootstrapper.cs) 优先打开整个解决方案。
3. 工程文件、共享 props/targets、链接文件或条件编译变化时使对应映射失效。多工程共享文件保留所有所属工程，无法确定时按范围重新发现并分批验证。不能仅靠最近目录推断归属，不能全局排除 Tests、Samples 或用户选中的目录。纯重绑批次断言 Roslyn 打开次数为 0。
4. 每次仅允许一组重型工作区，合并相同范围的待处理变更。按需释放工作区和编译对象，前台回合到达后在批次边界暂停新批次，保留未完成项和版本校验。限制饥饿，回放窗口须等索引最终完成，记录总耗时和积压。保持定期校准和删除检测。
5. 若工程范围收紧后 Core 仍长期保留大量编译内存，才启用短命索引进程。沿 [语言索引注册点](../../Source/PuddingCodeIntelligence/DependencyInjection.cs) 替换 C# 实现，保留 `ILanguageCodeIndexer`、逐文件和批量能力。先抽离无写库的提取逻辑，子进程只输出有界分批结果，Core 独占原子写入和版本推进。覆盖全量、单文件和批量三条入口，异常或取消返回可重试，禁止半批推进。新组件按[组件交付规程](../10_conventions/组件化交付规程.md)独立测试后再接入，不让 [PuddingCodeIndex 反向依赖语言层](ADR-089-索引组件拆分设计-2026-09-23.md)。

验收对照 [批量提取测试](../../Tests/Pudding.CodeIntelligence.Tests/PuddingCodeIntelligence/CSharp/RoslynCSharpIndexerBatchTests.cs) 与 [协调器测试](../../Tests/Pudding.Retrieval.Tests/PuddingCodeIndex/Services/CodeIndex/CodeSourceMaintenanceCoordinatorTests.cs)。比较符号、引用、关系、依赖失效、删除与失败重试结果。进程隔离仅用于释放生命周期较长的对象，合计峰值仍需满足第 1 节。

## 5. 第三个补丁：释放确实不用的会话对象

**先修清理路径不一致。** [ContextWindowManager](../../Source/PuddingRuntime/Services/ContextWindowManager.cs) 的 `InvalidateHistory` 会清理 `_durableMessageIds`。另外两条过期路径 `CleanupExpiredHistories`、`CleanupExpiredSessions` 直接删除历史和时间戳，遗漏了这张以消息对象为强引用键的表。过期会话仍可能持有旧消息。实际滞留字节须通过对象计数或堆快照核实。

- 提取一个返回是否删除成功的 `RemoveHistoryState`。所有路径共用它清除历史、最后访问时间、超时值和持久身份表。保留三条调用路径的业务差异。压缩后失效不能终止会话或清分发去重记录。只有终态清理才释放对应的工作摘要重试状态与运行时状态。会话重用时按同一把会话锁或代号校验，防止过期任务删除新一轮的数据。
- [流式](../../Source/PuddingRuntime/Services/AgentExecution/StreamingTurnRunner.cs)和[非流式](../../Source/PuddingRuntime/Services/AgentExecution/BufferedTurnRunner.cs)入口都在新回合开始时触发过期清理。增加单一低频维护任务，在没有新请求时也可释放已过期的缓存，每次限制处理数。避开执行中、等待事件、正在压缩及未完成持久化的会话。先做可重建性检查，缓存驱逐不调用会话终止。
- [WarmPrefixCandidateRegistry](../../Source/PuddingRuntime/Services/WarmPrefixCandidateRegistry.cs) 已有 64 项和 30 分钟上限。复用现有过期收集逻辑，让空闲时也能在锁外异步释放候选。对真正结束的会话调用 `DiscardAsync`。保留正常跨回合复用，避免每轮重建。对 [ContextUsageSnapshotStore](../../Source/PuddingCore/Platform/LlmOptions.cs) 内按会话分组的用量记录，待计费配对完成再按保留期清理，不提前丢弃已冻结的调用。

**长会话单独处理。** `HistoryPruningMaxMessages=100` 限制的是恢复阶段。现场出现已恢复 100 条、运行中 239 条，是 `TryHydrateStreamHistoryFromDbAsync` 为保留更完整前缀而做出的选择。不要把活动列表直接截成最后 100 条。

在 [TurnCompactionCoordinator.TryWarmPrefixCompactionAsync](../../Source/PuddingRuntime/Services/AgentExecution/TurnCompactionCoordinator.cs) 复用已有字节测量，先统计原文、工具结果、附件和候选占用。若回放证实历史占用显著，再给 [PrefixCompactionPolicy](../../Source/PuddingContextPolicy/PrefixCompactionPolicy.cs) 增加内存压力下的提前准备条件。只在完整工具轮边界提交，重验历史版本、持久 ID、覆盖范围与未配对工具。摘要成功持久化后再替换历史和身份映射。取消、验证失败或压缩无收益时保留原文。

验收用可控时钟创建 1,000 个短会话并过期，检查历史、身份映射和候选对象回到基线。补并发续聊、普通失效、等待事件、工具调用配对、跨回合复用、摘要失败回滚测试。复用 [ContextWindowManagerTests](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ContextWindowManagerTests.cs) 与 [WarmPrefixCompactionApplyTests](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/WarmPrefixCompactionApplyTests.cs)。

## 6. 后续补丁由数据决定

| 判据 | 改造入口和动作 | 必须保留的行为 |
|---|---|---|
| 每轮构造报文时分配陡增 | [TurnToolCatalog.BuildFrozenToolManifest](../../Source/PuddingRuntime/Services/AgentExecution/TurnToolCatalog.cs) 在冻结清单上缓存与协议、模型、工具版本匹配的序列化和计数结果。[MeasureLlmRequest](../../Source/PuddingCore/Platform/LlmOptions.cs) 复用工具测量，新工具追加时使相关缓存失效，回合结束释放。 | [ToolExposurePlanner](../../Source/PuddingRuntime/Services/Tools/ToolExposurePlanner.cs) 的 `EvictOnlyAtSessionStart` 会主动推迟淘汰。保留已承诺工具、顺序、权限隔离及搜索恢复路径。104 个工具的约 172 KiB 定义本身解释不了几百 MiB 的上涨。 |
| 开启报文诊断时分配明显增加 | [LlmRequestCapture.WriteAsync](../../Source/PuddingCore/Observability/LlmRequestCapture.cs) 当前会读出字节数组并解码全文。先在相同回放中比较开关。在 [OpenAI 网关](../../Source/PuddingGateway/Llm/OpenAiLlmGateway.cs) 试点发送与指纹共用同一份 UTF-8 字节，按需扫描图片字段和推理参数，对超限文本跳过全量分词。 | 保持原始报文字节、内容头、未知长度语义、取消与重试。脱敏后的字符阈值与现有诊断一致。不能把尚在发送的缓冲区归还。 |
| GC 已提交下降，私有提交仍高，且 SQLite 页缓存实测占比较大 | [PlatformSqliteConnectionInterceptor](../../Source/PuddingPlatform.Persistence/Data/PlatformSqliteConnectionInterceptor.cs) 目前每个连接设置 32 MiB 目标。先统计实际活跃连接、每连接缓存和命中率，在副本上分组比较 32、16、8 MiB。[SqliteCodeIndexStore](../../Source/PuddingCodeIndex/Storage/SqliteCodeIndexStore.cs) 的 128 MiB 设置只在特定查询连接上生效，先测同一时刻重叠的查询数。 | 配置上限不等于已占内存。若读放大、锁等待或查询尾延迟恶化，撤销该档。不要全局禁用连接池、强制回收或清空工作集。 |
| 活对象显著小于 GC 已提交，其他补丁后仍未过线 | 在独立回放中将现有 Server GC 和 Workstation GC 作单变量对照，评估回落速度、吞吐、暂停和峰值。参考[既有实测](../14_reports/Core内存口径与占用归因-2026-10-02.md)。 | 不把 GC 堆上限当成进程内存上限。未经压力验证不把配置写入用户环境。 |

## 7. 交付顺序与回退

每批独立提交，先建基线，再依次交付向量读取、增量工程范围、会话清理。先在相应组件测试工程定向跑绿，再做组合验证。涉及新增组件时按 S1–S4 独立通过后才进入 S5 装配。每次复测先前通过的负载，不能把不同试验节省的字节相加。

建议验收脚本落在 `TestScripts/test-core-memory-budget.ps1`。给基线和候选各准备隔离目录，按 AB、BA、AB 顺序跑三对。每次从同一快照恢复，先预热，再重放 200 条以上会话、至少 20 轮工具调用，穿插 2 个 C# 文件的增量更新和一次工程配置变化，最后停发请求并等待所有队列排空。索引未完成、回放失败或采样缺失均不得当作节省。另跑 2 小时多会话循环，比较每轮空闲期低点与缓存条目数。

建议质量门槛为检索结果及范围隔离一致、工具可达性不变、索引无漏项、无新增超时或内存不足，首字与检索 P95 相对基线回退不超过 10%，索引完成耗时回退不超过 20%。同时报告前缀命中与总输入 token。任何质量项不通过先回退对应补丁，保留采样。若仍未减半，按剩余最大内存类别继续归因，不以下调采样频率、延后索引或关闭功能作为交付。
