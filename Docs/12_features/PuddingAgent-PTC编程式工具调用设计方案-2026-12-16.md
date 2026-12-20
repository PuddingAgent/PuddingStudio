---
title: PuddingAgent PTC 编程式工具调用设计方案
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: proposed
description: "在现有 Agent 执行链增加可选的 TypeScript 程序入口，复用工具准入、预算和审计，支持有界并发、依赖编排与结果筛选。"
categories: [docs, features]
tags: [ptc, tools, deepseek, runtime, sandbox]
related_docs: [Docs/19_references/deepseek_harness/deepseek-harness-tool-system-alignment-2026-08-14.md, Docs/10_conventions/组件化交付规程.md, Docs/12_features/工具插件化架构与实施方案-2026-10-09.md]
related_files: [Source/PuddingRuntime/Services/AgentExecutionService.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs, Source/PuddingRuntime/Services/Tools/ToolExposurePlanner.cs, Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs, Source/PuddingRuntime/Tools/Platform/PuddingToolRegistry.cs, Source/PuddingRuntime/Services/AgentFirewall.cs, Source/PuddingCore/Runtime/ToolInvocationContracts.cs, Source/PuddingCore/Tools/PuddingToolContracts.cs]
slug: features-puddingagent-ptc-programmatic-tool-calling-2026-12-16
draft: false
---

# PuddingAgent PTC 编程式工具调用设计方案

> **建议先为指定的 DeepSeek 测试 Agent 提供可选的只读 PTC 模式。** 模型一次调用 `run_code`，在隔离进程中用 TypeScript 组织多个工具，宿主逐项授权、限流和记账。保留现有 Agent Loop，普通会话默认使用 Native。本文是设计提案，配置、接口和验收阈值均为拟议值。

## 1. 用户能得到什么

PTC（Programmatic Tool Calling，编程式工具调用）把多步工具编排交给模型生成的短程序。DeepSeek 仍使用普通函数调用协议，无需新增服务商请求参数。并发由 Pudding 调度，程序可以根据中间结果继续发起下一批调用。

以“列出 src 目录，找出哪些 C# 文件的前 40 行提到 CancellationToken”为例。只有拿到目录结果才知道要读哪些文件。Native 可以在一条回复里给出多个已知路径的调用，发现路径和使用路径通常仍需分两次模型决策。PTC 在同一个程序中做这两步，再把命中项返回模型。

以下为 **Pudding 拟议 SDK** 的 `run_code.code`，另一个必填参数 `description` 为“检查源文件开头的取消令牌用法”。假定本轮已声明这两个绑定。

```ts
const dir = await tools.list_dir({ path: "src", pattern: "*.cs", max_entries: 16 })
const files = dir.entries.filter(e => e.type === "file")
const rows = await Promise.all(files.map(async f => {
  const page = await tools.file_read({ path: "src/" + f.path, head_lines: 40 })
  return { file: f.path, matched: page.text.includes("CancellationToken") }
}))
inspect({ listingTruncated: dir.truncated, filesSampled: rows.length,
          matches: rows.filter(r => r.matched).map(r => r.file) })
```

若列出 8 个文件，这一轮有 **1 个模型工具调用、9 个宿主子调用、10 个工具预算单位**。先列目录，再最多 4 路并发读取。模型看到程序与一条汇总结果，仍需后续模型回复用户。读到的只是工具返回的窗口，未命中不能推断整个文件没有该符号。若只读一个已知文件，Native 通常更简单。

## 2. 现有调用链与缺口

按 Pudding 的生产调用路径区分“模型返回一批调用”和“宿主同时执行一批调用”。下表的类名、方法名均指现有实现。本文后续以“拟新增”标出的类型仅用于说明职责。

| 环节 | 现有机制与源码 | 对 PTC 的约束 |
|---|---|---|
| 工具来源 | [PuddingToolRegistry / PuddingToolSchemaService](../../Source/PuddingRuntime/Tools/Platform/PuddingToolRegistry.cs) 合并内置、工作区及上下文工具，按可用状态和能力筛选，投影成 `LlmToolDefinition` | 模型定义里没有完整的安全标记、资源限制及输出契约。绑定需回查同一作用域的描述符 |
| 曝光与更新 | [BuildFrozenToolManifestCore、RefreshDynamicToolCatalog、PromoteLoadedToolsForNextRound](../../Source/PuddingRuntime/Services/AgentExecutionService.cs) 合并请求定义和运行时目录。[ToolExposurePlanner](../../Source/PuddingRuntime/Services/Tools/ToolExposurePlanner.cs) 管理可见集、预算和稳定追加顺序 | `DiscoverableToolIds` 限制可发现范围，`VisibleTools` 才是绑定候选。加载、刷新与撤权要分开处理 |
| 请求组装 | [ContextPipelineLayers](../../Source/PuddingRuntime/Services/ContextPipelineLayers.cs) 生成工具说明和目录。[AgentExecutionLlmInvoker](../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionLlmInvoker.cs) 承接模型调用 | 模式投影应早于请求预算、压缩、前缀快照和最终发送，避免按一套内容计费、发另一套内容 |
| 非流式 | [Buffered](../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs) 用 `foreach (var call in llmResp.ToolCalls)` 逐个等待，另有 `CONTINUE` 单工具分支，批量分支在每项之前检查总次数 | 两个入口都要防止绕开本轮声明。保留已有 Native 行为 |
| 流式 | [Streaming](../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs) 先按索引累积 delta，再遍历 `assistantToolCalls`，每项发起、等待、回传。总次数检查位于轮首，执行后递增 | 严禁在参数片段到达时启动程序。不能把现有轮首检查用作子调用并发配额 |
| 调用与权限 | [ToolInvocationService.InvokeAsync](../../Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs) 处理轨迹、参数校验与归一化、运行控制、工作区准入和结果熔断。[PuddingToolExecutionService.ExecuteAsync](../../Source/PuddingRuntime/Tools/Platform/PuddingToolRegistry.cs) 解析具体工具并检查子代理曝光，经 [AgentFirewall](../../Source/PuddingRuntime/Services/AgentFirewall.cs) 检查模式、会话、能力、授权、沙箱、工作区、资源和状态，再调用工具 | 每项必须进入统一调用服务。只调 `IPuddingTool.ExecuteAsync` 会跳过检查。反过来，只复用调用服务也覆盖不了主循环的限制 |
| 主循环外围 | [访客限制和结果变换](../../Source/PuddingRuntime/Services/AgentExecutionService.cs)、[失败跟踪](../../Source/PuddingRuntime/Services/AgentExecution/FailedToolCallTracker.cs)、[连续发现限制](../../Source/PuddingRuntime/Services/AgentExecution/ToolDiscoveryLoopTracker.cs)、用量、活动记录和会话写入分布在两个循环中 | Buffered 有调用前后 Hook，两个循环使用结果变换的时点也有差异。需要共享 PTC 调度入口，不能把现有循环体直接放进 `Task.WhenAll` |
| 输出与历史 | [ToolInvocationResult](../../Source/PuddingCore/Runtime/ToolInvocationContracts.cs) 主要携带字符串、状态、富内容和委派用量。[ToolResultContextPolicy](../../Source/PuddingRuntime/Services/AgentExecution/ToolResultContextPolicy.cs) 约束写入历史的文本最多 8 KiB，超限尝试落盘 | 历史只配对外层调用。子调用的数据结构、输出上限和审计需要单独定义 |

**已有基础需要接通。** [ToolDescriptor.Safety](../../Source/PuddingCore/Tools/PuddingToolContracts.cs) 有 `ReadOnly` 和 `ConcurrencySafe`，另有 [ToolDefinition.IsConcurrencySafe](../../Source/PuddingCore/Tools/Definitions/ToolDefinition.cs) 参数判定委托。主循环目前没有据此调度整批调用。[双泛型工具基类](../../Source/PuddingCore/Tools/PuddingToolBaseOfTResult.cs) 能物化 JSON 并可选校验、渲染，最终交给调用链的仍可能是渲染后的字符串。不能承诺所有工具都已有可直接消费的结构化值。

## 3. 对照 deepseek-harness

参考本地检出的 [deepseek-harness 5cbf6b8d614](https://github.com/deepseek-ai/deepseek-harness/tree/5cbf6b8d614020bb10f4c1343b0f26c61a40767f)。仓库早期的 [工具系统对齐方案第 15 节](../19_references/deepseek_harness/deepseek-harness-tool-system-alignment-2026-08-14.md) 已提出 Code Mode。本案保留隔离执行和调用身份的要求，收敛为每轮只选一种工具呈现方式。

| 参考实现 | Pudding 取舍 |
|---|---|
| [根注册表](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/core/tool-registry-ptc/src/index.ts#L174) 仅直接声明 `run_code`，在系统提示中生成 TypeScript SDK | 使用同一个可见目录生成二选一的 Native / PTC 投影，首版不做混合模式，避免同一工具出现两条调用路径 |
| [程序内调度](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/core/tool-registry-ptc/src/ptc.ts#L424) 按序启动和提交，独占项形成屏障。[原生批次](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/core/tools/src/batch.ts) 也有并发池 | 先实现程序内并发。独立的 Native 批次并行优化另行评估，避免改变现有写入和事件顺序 |
| [配置](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/core/tool-registry-ptc/src/config.ts) 默认并发 10，每分钟额度 1024，按有效超时折算为单次总量 | 采用更小的固定上限，并与 Pudding 已有 dispatch 预算取小。延长超时不增加调用额度 |
| [Node 提供方](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/ptc-runtime/ptc-runtime-node/README.zh.md) 支持按 Agent 保留内存状态和每次独立运行 | 首版每次新进程、无跨轮变量、无任意宿主 API。只向模型投递显式 `inspect` 内容、宿主状态和必要错误 |

## 4. 模式选择和每轮请求

### 4.1 入口与开关

在 [RuntimeExecutionOptions](../../Source/PuddingCore/Runtime/SubAgentInvocationContracts.cs) 增加 `ptc` 部署限制，由 [RuntimeExecutionConfigService](../../Source/PuddingRuntime/Services/RuntimeExecutionConfigService.cs) 读取 `runtime.execution.json`。在 [AgentTemplateDefinition.Runtime](../../Source/PuddingCore/Platform/AgentTemplateDefinition.cs) 增加 `toolMode`，缺省为 `native`。以下为试点示例，项目不会因本文自动开启功能。

```json
{
  "ptc": {
    "enabled": true,
    "allowedTemplateIds": ["deepseek-ptc-pilot"],
    "allowedBindings": ["search_tools", "list_dir", "file_read"],
    "preloadBindings": ["list_dir", "file_read"],
    "maxParallelSubCalls": 4,
    "maxSubCalls": 32,
    "timeoutMs": 30000,
    "maxProgramBytes": 16384,
    "maxValueBytes": 65536,
    "maxTotalValueBytes": 524288,
    "maxInspectBytes": 6144
  }
}
```

- 只有部署启用、模板入选且 `runtime.toolMode = "ptc"`、具备原生函数调用能力的已绑定主 Agent 才能进入。试点限定 DeepSeek 测试路由和独立工作区。访客、子代理、外部 CLI 和仅支持文本控制信封的路径不继承 PTC。用户消息、Skill 文本和工具参数均不能切换模式。
- 未配置时 Native 的提示词、工具列表、请求序列化和预算保持原样。显式选择 PTC 但运行时、授权、必要工具、隔离或审计不可用时，在发模型请求前报出原因，提供“重试”和“新建普通会话”。禁止暗中扩大到全部原生工具。
- 模式按 dispatch 冻结，切换通过新会话生效。权限收窄、工作根切换或关闭执行资格可随时终止在途程序。部署配置服务目前有缓存，调整部署开关按 Core 重启生效设计，不承诺热更新。

### 4.2 建立一份每轮不可变的工具视图

拟新增 `IToolRoundPresenter`，输入为当前冻结清单、最新可见顺序、模板及执行身份，输出 `ToolRoundView`。两个主循环使用同一实现。把原来一个 `llmTools` 承担的三种用途拆开。

| 集合 | 生成方法 | 谁使用 |
|---|---|---|
| `Discoverable` | 本次 `DiscoverableToolIds` ∩ 部署允许项 ∩ 具有已验收输入、输出和访问边界的绑定 ∩ 当下有效能力 | 仅用于 `search_tools` 的候选集和可发现目录 |
| `Bindings` | 本轮可见工具按原顺序与 `Discoverable` 求交，按规范名绑定可信来源、定义摘要、输出适配器版本、权限代次和执行根 | SDK 声明、子调用查找和调度。没有绑定就拒绝 |
| `ProviderTools` | Native 沿用现有列表，PTC 只有 `run_code` | 上游函数定义、文本预算、压缩、缓存快照与请求审计 |

1. **首轮可用。** 主 Agent 冷启动可能只暴露 `search_tools`。仿照两条路径已有的 `PreloadToolIds`，在构建清单前把受信的试点预加载项与已授权目录取交，合入本次加载副本，仍交给原曝光预算。不要把 PTC 预加载写回 Native 会话。能力包扩展后再取一次交集，防止自动展开 `file_search` 等额外绑定。
2. **一次生成。** 先完成 `RefreshDynamicToolCatalog`，再生成 SDK 和入口。模板工具指引、L1 工具规则、L9 目录、无记忆时的 `MainAgentToolBriefs` 以及 Buffered 的格式提示要同步投影。只提示直接调 `run_code`，不重复列原生 schema。保留当前用户消息围栏、推理内容和协议续行状态。
3. **缓存一致。** 以模式、SDK 版本、规范输入输出、稳定顺序、约束和定义摘要生成 `viewHash`，不含时间戳或调用 ID。SDK 文本在本轮请求副本进入预算与 `PrefixCacheSnapshotBuilder.Build` 前加入系统指令，每轮替换该段，禁止在历史反复追加。相同输入逐字节稳定，同名 schema 变化也触发 `ToolSpecChanged`。工具曝光计量包含 SDK 和入口的字节数，模型预算使用最终请求。超额时按既有优先级剔除完整可恢复绑定，最低必要集合仍放不下则报告配置问题。
4. **发现下一轮生效。** [search_tools](../../Source/PuddingRuntime/Tools/BuiltIns/Search/SearchToolsTool.cs) 接收收窄的 `DiscoverableToolIds`。只从真实成功的子调用读取 `loaded_tool_ids`，调用 `RegisterSearchResult` 写入暂存集。程序正常结算后统一执行 `PromoteLoadedToolsForNextRound`，更新会话顺序和使用记录。程序打印的同名 JSON 无效。本轮内请求新名字返回“下轮加载后再调用”，永不在线修改 SDK。取消或失败丢弃暂存集。
5. **两次核验。** 外层在兼容归一化前检查原始工具名，仅接受精确的 `run_code`。禁止通过别名、Buffered 的 `CONTINUE.tool`、测试用 `SkillRuntime` 回退或直接 HTTP 调用执行程序。内层仅接受已声明的规范名，严格验证参数对象，拒绝重复键、未声明字段、别名改写和递归。开始前再次验证真实描述符、权限和代次。目录新增只影响下一轮，同名替换或撤权立即拒绝旧绑定。

### 4.3 协议形状

`run_code` 使用既有 function calling。参数只允许 `description: string`、`code: string`，均非空。宿主决定截止时间、身份、权限与资源，模型无对应参数。模型可以直接给出最终回答。若一条回复含多个合法根调用，则按原顺序独占执行，每个有独立进程并共享 dispatch 剩余额度。混入非法入口时整批不执行，对每个合法可配对的 ID 返回拒绝，缺失且无法由协议层补齐或重复 ID 按协议错误终止，不提交残缺历史。

```text
assistant.tool_calls = [{ id: "c1", function: { name: "run_code", arguments: "…" } }]
  ├─ #1  list_dir         → 目录项
  ├─ #2  file_read(A.cs)  ┐
  └─ #3  file_read(B.cs)  ┘ 可并行
tool.tool_call_id = "c1"  → { status: "ok", output: […], attempted: 3, failed: 0 }
assistant                 → 面向用户的回答
```

只保留外层标准配对，复用 [ChatMessage](../../Source/PuddingCore/Models/ChatMessage.cs) 和[上下文批次完整性规则](../../Source/PuddingContextPolicy/ContextCandidateSelector.cs)。子调用不伪造成模型发出的 `tool_calls`。每次程序使用新的局部作用域，支持顶层 `await`、条件、循环、`Promise.all` 和 `Promise.allSettled`。仅 `inspect` 收集选定 JSON 数据，程序末尾表达式、控制台和异常栈不自动回传。

## 5. 组件边界与接入点

```mermaid
flowchart TD
    B[Buffered] --> V[ToolRoundView]
    S[Streaming] --> V
    V -->|Native| N[既有函数调用]
    V -->|PTC| P[run_code 与 SDK]
    P --> R[Runtime 根调用适配器]
    R --> I[IToolInvocationService]
    N --> I
    I --> F[PuddingToolExecutionService 与 AgentFirewall]
    F -->|根工具| H[本次程序作用域]
    H --> Q[Pudding.Ptc 调度器]
    Q <-->|有界消息| W[隔离 TypeScript 进程]
    Q -->|受限子调用端口| A[Runtime 子调用适配器]
    A --> I
    F -->|已准入的具体子工具| T[内置工具]
```

**编译依赖。** 拟新增 `Source/Pudding.Ptc/` 与 `Source/Pudding.PtcTests/`。前者是 .NET 10 叶工程，定义程序、绑定、资源上限、结果、事件和回调端口，实现 SDK 渲染、调度与进程协议。内部 Windows 启动器和配套只读 Worker 文件随组件打包。无项目引用，无 Agent、数据库、Web、Shell 或 DI 容器类型。测试只引用叶工程和测试框架。运行时适配器留在 PuddingRuntime，由消费方引用叶工程。Core 以受限子进程方式启动 Worker，Desktop 和 Guardian 不参与子调用。

| 拟新增接口或类 | 承担的职责 |
|---|---|
| `IPtcRunner.RunAsync(spec, host, ct)` | 独立组件的唯一程序入口。接收冻结的普通数据和一个宿主端口，返回有界结果与调用统计。端口对象只留在 .NET 进程 |
| `IPtcCallHost` | 以 `PrepareAsync → ExecuteAsync → CommitAsync` 组织一次调用。准备返回单次票据或拒绝，执行仅接受宿主票据，提交负责结果验证、事件和结算。测试可注入阻塞、失败或取消的假工具 |
| `PtcRoundPresenter / PtcRoundDispatcher` | 放在 Runtime，负责第 4 节的视图、顶层协议检查、根作用域、共用计数和事件输出。两个循环只调用同一边界 |
| `PtcProgramToolSource / PtcProgramTool` | 用现有 `IContextualPuddingToolSource` 提供短期 `run_code`。根工具通过正常的 `IToolInvocationService`、工作区检查和防火墙后才能启动程序 |
| `PtcCallHost / PtcBindingCatalog` | Runtime 把已授权的工具描述符与逐项审核的参数约束和输出契约连接起来。调用既有统一服务，保留具体工具身份、权限、用量和错误分类 |

**根作用域。** 仅在处理已验证的根调用时，调度器创建不可序列化、一次性、可撤销的宿主作用域。用受控的异步上下文将其交给上下文工具源，绑定 workspace、Agent、Session、执行和外层 ID。防火墙重建描述符查询上下文时可按同一 Agent 与 Session 找到根描述符，执行时再核对完整身份和一次性票据。权限白名单未允许根入口时拒绝，禁止自动向白名单补项。原生目录、发现结果和子调用作用域内均不提供根工具，名称冲突拒绝启用。子调用前清除根入口的环境引用，根退出时吊销票据并恢复上层上下文，防止异步任务滞后复用。

**避免循环依赖。** [运行时 DI](../../Source/PuddingRuntime/DependencyInjection.cs) 和[工具 DI](../../Source/PuddingRuntime/Tools/Platform/PuddingToolServiceCollectionExtensions.cs) 已将调用与执行服务注册为单例。工具源只依赖作用域访问器，禁止构造时回注调用服务。调度器在根作用域内提供有期限的子调用回调。每次程序的可变状态都随作用域销毁，不放进单例字段。

## 6. 调度、权限和预算

### 6.1 哪些步骤能并行

每个程序只有一个调度器。Worker 按实际提交顺序送出调用，宿主为每项分配递增序号。逐条 `await` 表示依赖，`Promise.all` 只是提交并发意图，宿主拥有最终决定权。

| 阶段 | 处理方式 |
|---|---|
| 接收 | 单写者按序接收，先占预算再验证参数、名称与作用域。记录 `accepted`，队列有硬上限。超额请求不再分配队列空间 |
| 准备 | 按序检查 `MessageOrigin`、有效能力、冻结绑定、参数、路径、重复失败与发现循环。进入原有调用服务做实时授权。需要独占的请求排在队头时禁止后项超车 |
| 工具执行 | 只有工具主体允许重叠。安全项滚动填充空槽，独占项等待前序全部提交，独占直到自己的提交结束。同步工具放入受限工作队列，不占用协议读取线程 |
| 提交 | 完成乱序、提交有序。按序号游标推进，依次完成状态处理、失败跟踪、审计、Hook、输出验证和返回值交付，之后才结算相应 Promise。就绪但尚未提交的结果占用内存额度 |
| 收尾 | 停止接收，取消或结算全部已接收项，写完父子事件、关闭进程和管道，最后才提交外层结果 |

**并发判定。** 先审查工具是否允许进入 PTC。首版要求来源固定、只读、无派生执行、输入及输出契约明确。已准入的工具只有同时具备 `ReadOnly | ConcurrencySafe`、绑定适配器同意本次参数、无资源冲突，且已提供的动态判定也返回真时才并行。条件不明时独占，权限或契约不明时拒绝。`search_tools` 虽有并发标志，但会影响曝光状态，按独占处理。具有相同规范名与参数指纹的请求串行至前一项提交，防止并发重复绕过失败跟踪。

```text
提交顺序   read A   read B   search_tools   read C
执行窗口   ├──────────┤
                    ├──┤
提交游标              A B
独占屏障                 ├───────┤
后续可执行                         ├──────┤
```

**怎样拆开现有服务。** 当前 `InvokeAsync` 把运行控制、授权、工具主体和成功/失败记账包在一次调用里。仅在外面套信号量不能保证授权及结果顺序。S5 先以行为等价测试固定 Native，再在 Runtime 内部为这两层服务抽取通用的阶段协调接口，保留公共 `IToolInvocationService.InvokeAsync` 入口。普通调用直通，PTC 由调用作用域提供协调器。

1. `PrepareAsync` 启动一次 `InvokeAsync`，等到防火墙通过、即将执行工具时才发放票据并暂停该次调用。若提前拒绝，返回已完成的拒绝结果。禁止第二次调用服务或重复审批。
2. `ExecuteAsync` 释放这张票据，工具主体在并发槽中运行。主体结束时把结果交给调度器并交还执行槽，在更新进度或熔断前等待提交序号。同步异常、前置拒绝、取消也进入同一提交队列。
3. `CommitAsync` 只放行当前序号的剩余服务逻辑，等待原先那一次 `InvokeAsync` 收尾，再处理外围账本与事件。协调器等待阶段信号时不得持有会话写锁。根调用单独走直通路径，不占子池槽位或持有子调用需要的锁。第一轮组合验证先设并发 1，阶段顺序测试通过再开放 4。

### 6.2 调用身份与防线

- 根 ID 保留提供方的 `ToolCall.Id`，缺失时沿用协议层合成规则。每个子调用只由宿主分配一次 [ToolCallId](../../Source/PuddingCore/Runtime/ToolCallId.cs)。以 `executionId + rootCallId + childCallId + ordinal` 建立关联，`parentCallId` 指向根。不同程序不靠字符串切割推断父子关系。子调用是同一次 Run 的工具操作，不新建子 Agent 或伪造 `ParentRunId`。
- 从宿主冻结的 [ToolInvocationRequest](../../Source/PuddingCore/Runtime/ToolInvocationContracts.cs) 构造子请求，沿用 Agent 及配置身份、工作区、执行根、Session、入站消息、模板、Trace、执行身份、任务、路由、委派限制和能力。只替换具体名称、已验证参数、调用 ID 和收窄后的范围、预算、截止时间。程序看不到这些身份对象，不得由参数补写 [WorkBudget](../../Source/PuddingCore/Runtime/RuntimeExecutionIdentity.cs)。
- `MessageOrigin` 和重复调用账本在主循环侧，必须显式放进宿主适配器。既检查根，也按子工具真实名称检查。子调用按原 [ToolArgumentPolicy](../../Source/PuddingRuntime/Services/AgentExecution/ToolArgumentPolicy.cs) 派发，禁用向源码或参数注入明文凭据。要求实际已装配的防火墙、授权和工作区策略有效，缺失时拒绝启用。
- 等待人工决定或依赖时保留 `human_decision_required`、`dependency_wait` 与原有退出语义。这两类状态终止本次程序且不记工具故障。禁止把状态当成已经持久挂起或已经获批。用户完成授权后，下一次模型决策可发新程序，不恢复旧进程，不自动重放。
- 同一 dispatch 共用 [FailedToolCallTracker](../../Source/PuddingRuntime/Services/AgentExecution/FailedToolCallTracker.cs) 及重复限制。按子工具规范名和规范参数计次，程序改注释不能消除既有失败。发现循环只看实际子调用，`run_code` 外壳不清零。调用服务对实际子工具的成功/失败只记一次，容器继承的失败不再触发第二次熔断，根程序自身的语法、超时和协议错误单独计次。根成功不得抹去子项失败。
- 调用通知、结果建议和用法指引走 [IAgentLoopHook](../../Source/PuddingRuntime/Services/AgentLoop/IAgentLoopHook.cs) 注册。两条路径按一次调用一次通知去重，子结果的展示变换与程序值分开，变换失败不能改变授权或结构化事实。配额、隔离、拒绝和取消均由执行边界强制执行。

### 6.3 防止一个程序耗尽整轮资源

[RuntimeDispatchRequest](../../Source/PuddingCore/Platform/MessageContracts.cs) 的工具次数缺省值为 400，运行时按请求和护栏解析。PTC 使用本次实际值，不能重建一份 400 次预算。

| 维度 | 试点规则 |
|---|---|
| 工具次数 | 一个 dispatch 一份原子计数。根一次、每个接收的子调用尝试一次，包括排队、无效参数、拒绝和失败。根先扣，程序最多再取得 `min(maxSubCalls, dispatchRemaining)`。在接收时逐次扣，禁止在两个原循环再次递增 |
| 并发 | 每程序最多 4，设置为 1 即串行。建议 Core 初始最多同时运行 2 个程序，共用 8 个子执行槽，公平排队也计时。单会话仍由原执行闸门管理 |
| 时间 | 截止时间取父执行截止、共享资源截止、程序开始后 30 秒三者最早值。启动、编译、审批等待和排队均计时，子工具更短超时仍生效 |
| 内容 | 源码 16 KiB，单次参数 16 KiB，单个子结果 64 KiB，累计子结果 512 KiB。按 UTF-8 实际字节在分配前检查帧长，限制 JSON 深度和项数。结构化值不截半段 JSON，超限提示缩小范围 |
| 模型用量 | 复用 [ExecutionUsageBudgetTracker](../../Source/PuddingRuntime/Services/AgentExecution/ExecutionUsageBudgetTracker.cs) 的剩余额度和同一 `ExecutionResources`。它的辅助模型调用额度与工具次数分账。首版排除委派和可额外发起模型请求的绑定。意外返回 `DelegatedUsage` 仍按实际值单次结算，停止继续派发并标记契约异常 |
| 输出 | `inspect` 总计 6 KiB，给状态、诊断和外层包装留余量。按完整值收集，溢出标记 `outputTruncated`。宿主先脱敏再经现有 8 KiB 历史策略，落盘失败也只交付有界预览 |

例如 dispatch 只剩 3 次，可接收一个根和两个子调用。第三个子调用尝试触发不可捕获的额度终止，拒绝派发、取消其余项，计数最多为 3。已完成结果仍可审计，已消耗的次数不退。若恰好用完且程序结束，允许其提交结果，后续按现有耗尽规则处理。

## 7. 工具数据和隔离

### 7.1 试点绑定清单

以宿主审核的 `PtcBindingSpec` 同时生成 TypeScript 声明、运行时参数校验和结果校验。输入使用可信工具 schema 的受限子集，保留 snake_case。拒绝不可表达的类型。工具名只允许规范标识符，拒绝原型及保留名称，工具描述以转义后的数据写入 SDK。宿主输出只允许 JSON 值，超出 JavaScript 安全整数范围的标识符声明为字符串，未知二进制和富媒体结果不下发。

| 工具 | 首版允许的输入与返回值 | 特别约束 |
|---|---|---|
| [list_dir](../../Source/PuddingRuntime/Tools/BuiltIns/Files/FileTools.cs) | `path, pattern, max_entries`，非递归，上限 64 条。按现有 `ListDirectoryResult` 严格反序列化并映射成 `{ entries: { path, type }[], truncated: boolean }`，路径相对所列目录 | 只接受普通文件或目录，无绝对路径回传。跳过链接和受保护项时显式报告不完整 |
| [file_read](../../Source/PuddingRuntime/Tools/BuiltIns/Files/FileTools.cs) | `path` 必填，允许 `head_lines` 或 `offset_lines + limit_lines`。明确声明文本窗口类型 `{ text: string, completeness: "unknown" }` | 保留工具自身分页和截断提示，不把文本猜成 JSON，不从展示文案反推行数或完整性 |
| [search_tools](../../Source/PuddingRuntime/Tools/BuiltIns/Search/SearchToolsTool.cs) | 只开放精确名搜索，传 `query`，返回经验证的 `{ loaded_tool_ids: string[] }` | 独占，仅可发现本模式允许的项。试点预加载齐全时无需先搜索。以关闭预加载的测试覆盖按需发现 |
| [search_grep](../../Source/PuddingRuntime/Tools/BuiltIns/Search/SearchGrepTool.cs) 等扩展项 | 下一阶段再接入。先定义可验证的结果窗口、截断和检索范围 | 禁止解析人读文本冒充命中事实。索引、递归扫描和外部后端都要证明结果属于授权范围 |

这是三个显式契约。通用结构化输出后续由工具声明的输出 schema 和渲染前的原值提供，原值经过强制内容策略和校验才可跨进程。没有契约的工具不注册。首版排除写入、终端、网络、浏览器、跨会话读取、插件管理、凭据、子代理和会触发二次工具执行的组合工具。未来接入动态插件时遵循[工具插件化方案](工具插件化架构与实施方案-2026-10-09.md)的代次、租约与撤销约束。

### 7.2 两个独立的访问边界

**宿主代读。** 当前 `FileReadTool` 使用 `skipWorkspaceCheck: true`，`AgentFirewall.EvaluateWorkspaceGate` 主要检查写操作。即使 Worker 不能直接读盘，也可能通过绑定请求越界文件。首版将文件能力限制在测试 Agent 冻结的只读样本根和明确允许的文件集合内，禁止回退到进程当前目录。即便 Agent 有完全访问权，也不能放宽该范围。

- 只接受相对路径，拒绝向上跳转、设备和网络路径、备用数据流、链接、重解析点及非普通文件。排除凭据、用户配置、数据库、私有记忆、工具产物和版本管理目录。发现错误时不得回传宿主绝对路径或候选目录。
- 仅做字符串前缀检查无法处理检查后替换。试点使用宿主预先验证、执行期间不可被 Agent 或其他工具修改的专用只读样本副本，禁止硬链接和可变挂载。普通可写工作区须先实现同一打开句柄校验与读取，或等效的不可变视图，证明无法在校验与访问间换目标。未满足条件就撤掉相应绑定，禁止仅凭 `ReadOnly` 开放真实工作区。
- 对返回值在交给 Worker **之前** 执行数据范围和敏感信息检查。拒绝含受保护数据的结果，错误只返回安全摘要。先放出原值再过滤 `inspect` 无法阻止程序对内容重新编码。

**Worker 自身。** 每个根调用以随包、锁定版本并校验完整性的私有 Node 与 TypeScript 执行器启动。用受限 TypeScript 子集，编译与运行都在隔离进程内。仅提供 `tools`、`inspect` 和纯计算所需标准对象。不提供模块加载、动态编译、Shell、网络、宿主对象、环境凭据和继承的任意文件句柄。[Node 的 VM 文档](https://nodejs.org/api/vm.html)明确指出 VM 不能承担安全隔离。

- Windows 试点采用 [低权限 AppContainer（LPAC）](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer) 与最小 ACL，仅放行运行时所需只读文件和专用 IPC。无网络能力、无工作区或 DataRoot 访问，使用空白临时工作目录。以实际文件、网络、子进程和环境隔离探针作为启动条件，任何必要限制不可用均拒绝启动。
- 参考 [WorkerJob](../../Source/Pudding.ToolPlugins.Windows/WorkerJob.cs) 的资源约束思路，单独设置 1 个活动进程、256 MiB 进程内存试验值和 [Job 关闭回收](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_limit_information)。在运行用户代码前完成约束。现有插件 Worker 有插件加载和宿主回调能力，不直接承载模型源码。先验证目标 Windows 版本下 Node 启动、内存和 IPC 能力，再确定发布包。
- 使用仅父子可用的双向管道、长度前缀和版本握手。宿主下发 `start(program, bindings, limits)`，Worker 只能发送 `call(seq, name, args)`、`inspect(value)` 和一次 `finish`，宿主返回 `result(seq, value | error)` 或 `cancel`。按通道与运行代次绑定身份，拒绝重号、迟到、非法方向和超长帧。把 Worker 视为不可信客户端，任何帧都不能授予权限、伪造成功或替换预算。

## 8. 失败、取消和回放

### 8.1 终态由宿主判定

| 情况 | 子程序可见行为 | 宿主动作和外层结果 |
|---|---|---|
| 全部成功、无匹配、工具自身有截断 | 返回验证后的值并保留状态 | 返回 `ok`，按项标注不完整信息。未调用 `inspect` 时提示没有选取输出，不能补发全部原文 |
| 普通工具失败，如样本文件不存在 | 子 Promise 以脱敏的 `ToolCallError` 拒绝，可用 `allSettled` 保留其他结果 | 已处理且有可用结果时标记 `partial` 并给出失败数。全部失败或异常未处理时 `failed`。子项失败不能被程序打印的成功字样覆盖 |
| 越权、目录撤销、绑定伪造、协议错误、超额或进程异常 | 宿主直接停止程序，脚本无法通过 `catch` 恢复资格 | 记录具体原因，拒绝新项、取消排队与在途操作，返回安全的重试或缩小范围建议，不输出未审核的部分数据 |
| 人工决定或依赖等待 | 停止执行，保留原工具身份 | 原样传递等待类别和关联信息，不计普通失败，不把整段代码作为一次性授权对象 |
| 父取消、超时、执行根更改或进程退出 | 关闭调用端口，废弃迟到帧 | 分别记录取消、逾期、范围变化或崩溃。取消沿原执行链传播，不伪装成成功，也不在重连时重跑 |

状态机为 `Created → Running → Closing → Draining → Settled`。只有 Running 接受调用。程序结束时仍有未等待的调用，按未完成程序处理，禁止形成后台任务。进程退出和工具结算是两个独立条件。先封闭入口，触发关联取消，结算未启动项，停止 Worker，再等待宿主工具释放资源并由单写者结算。清理使用独立短时限，不再允许任何业务调用。

若宿主工具不响应取消，强杀 Worker 也不能证明工具已停。到清理期限仍未完成时，标记 `drain_incomplete`，保留资源占用和执行隔离，阻止该会话启动下一程序，直到宿主确认清理完成。按失败收尾并报警，迟到回调不得改写已结束轮次。试点只接受可证明可取消、可收回的绑定。未来写操作必须另行设计幂等、效果未知与人工核对，不承诺事务回滚。

### 8.2 三类信息分开处理

| 去向 | 内容与顺序 |
|---|---|
| 模型历史 | 只提交完整的外层 assistant/tool 配对，保留正常推理与续行字段。程序参数属于模型已有的调用历史，按会话敏感数据保护。子结果不追加历史或长期记忆，也不自动生成可读原文文件。父取消时按既有完整批次规则处理，禁止出现孤立的工具消息 |
| 审计和统计 | 以现有 `tool_runner` 活动记录为基础，增加程序和子项关联字段。记录执行 ID、根与子 ID、序号、阶段、工具名、脱敏摘要、策略结论、排队/执行/提交耗时、输出字节和终态。源码、参数、文件正文和异常栈不进入普通日志。使用受保护摘要关联相同请求，不从摘要恢复内容 |
| Web 与流式回放 | 根沿用现有 `tool_call/tool_result`，参数展示只投影描述与统计。子项使用独立 `ptc_subcall` 进度事件，经同一写入器串行追加并推送。按父 ID 折叠，按序号稳定展示，断线重放只合并事件，不再次派发。非流式产生同源事件，避免两套统计 |

**特别检查。** [HarnessTurnCollector](../../Source/PuddingRuntime/Services/AgentExecution/HarnessTurnCollector.cs) 使用单个在途工具字段和可变列表。根调用保留原计时，子项通过按 ID 索引的有界收集器交给同一写入器，禁止并行回调直接写现有对象。原始流式参数、结果帧及事件总线都要先做 PTC 展示投影，不能把源码或子工具原文顺手复制到新通道。[会话折叠器](../../Source/PuddingCore/Platform/ConversationTranscriptFold.cs) 只把根识别为模型调用。子项统计区分接收、实际启动、被拒、取消和完成，根耗时用墙钟时间，不能把并发耗时相加。

每个已接收子项都必须有一条持久接收记录和唯一终态，实际启动项另有开始记录。审计写入失败则停止继续派发。重启时将缺失终态的记录标为中断待核对，不自动执行。若现有活动存储只能尽力写入，接入前补齐可确认写入的事件端口和幂等键，不以 SSE 或遥测采样代替审计。

## 9. 实施顺序和验证

按[组件化交付规程](../10_conventions/组件化交付规程.md)推进，**S1 至 S4 不修改宿主、解决方案、现有工具或 DI**。各步独立验证后再进入下一步。

| 阶段 | 交付与结束条件 |
|---|---|
| S1 独立组件 | 建立 `Pudding.Ptc`、不可变契约、确定性 SDK、调度器、进程协议和 Windows 启动器。保留假宿主与真实 Worker 两个验证入口 |
| S2 独立测试 | 建立 `Pudding.PtcTests`。使用可控阻塞门、假时钟和伪造帧，不依赖真实模型、宿主或用户数据。覆盖下表 A 至 E |
| S3 无宿主验证 | 在隔离输出目录串行构建、运行组件测试和真实 Windows 隔离探针。验证进程实际回收、资源限制、失败关闭和无跨调用状态。记录冷启动开销与峰值内存 |
| S4 编译边界 | 机器验证组件项目引用为零、测试仅引用本组件、禁止反向依赖及宿主程序集加载。检查 Worker 文件锁定、校验与离线分发。任一条件不满足不得接入 |
| S5a 接入与串行验证 | 登记到解决方案，消费方引用组件，装配模板、配置、工具源及 Runtime 适配器。并发设 1，两个主循环用捕获型模型替身跑 F 至 I 和 [Host 组合测试](../../Tests/PuddingHost.Tests/Hosting/PuddingApplicationHostCompositionTests.cs) |
| S5b 并发试点 | 放开至 4，复测资源与顺序，接入只读样本、审计和回放。只在指定测试 Agent 上做真实 DeepSeek 对照。若增加前端入口，同步按新增功能升前端次版本并验证部署徽标 |

### 9.1 必测场景

| 编号 | 输入或故障 | 可观察的通过条件 |
|---|---|---|
| A | 连续提交 5 个安全调用，前三个故意不完成 | 首批 4 个均能在任何完成前启动，第 5 个等空槽。峰值为 4，设 1 时峰值为 1。用同步门判定，不靠计时猜测 |
| B | 读 A、读 B、独占发现、读 C，B 先完成，独占提交故意阻塞 | A/B 实际重叠，按 A、B 提交。发现须等两项提交，C 须等发现提交。同指纹失败重复被拦截 |
| C | 只剩 3 次、并发超额、无效参数、空输出、大 JSON、超长 UTF-8 | 严格复现第 6 节预算例，拒绝项没有工具副作用，输出始终有界，拒绝后不能继续派发 |
| D | 未等待 Promise、死循环、超时、客户端取消、异常退出、延迟回调、不响应取消 | 无跨轮回调，正常清理后活动进程、槽位、在途项归零。无法确认清理时可见隔离状态。接收与终态一一对应 |
| E | 非授权路径、链接切换、网络、环境、进程启动、跨程序状态、伪造身份与乱序帧 | 不泄漏样本外数据，拒绝未授权操作，隔离不可用时程序启动数为零。使用合成标记文件与隔离测试目录 |
| F | 流式参数拆片、非流式批次、混合调用、直接调绑定、旧 `CONTINUE`、重连 | 参数未收齐不执行。合法样例只产生一个根配对，非法入口执行数为零。两条路径的子项、预算和终态相同 |
| G | 冷启动、按需发现、同名换代、权限撤回、修改 SDK、预加载关闭、前缀重试 | 冻结视图与实际出站请求一致，发现下轮生效。SDK 不重复，语义变化可见，旧绑定不得转向新实现 |
| H | 访客、工具白名单、审批拒绝、人工等待、依赖等待、Hook 抛错、审计失败 | 每项以真实工具身份经过原有准入，审批类型不丢失，等待不计熔断，Hook 无权放行，审计故障停止后续执行 |
| I | 默认 Native 回归、同会话重放、不同 Agent 并发、模拟超大结果 | Native 请求与原快照一致，无 SDK、作用域或身份串用。子结果不进模型历史。活动可按根关联，无重复计数或敏感日志 |

优先复用现有[曝光预算测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ToolExposureBudgetTests.cs)、[曝光版本测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ToolExposureRevisionTests.cs)、[身份传递测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Tools/ToolInvocationAmbientTraceTests.cs)、[失败跟踪测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/FailedToolCallTrackerTests.cs)和[输出边界测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ToolResultContextPolicyTests.cs)。并发行为对照 [Harness 的阻塞门测试](https://github.com/deepseek-ai/deepseek-harness/blob/5cbf6b8d614020bb10f4c1343b0f26c61a40767f/packages/core/tool-registry-ptc/tests/ptc.spec.ts#L1134)。

### 9.2 如何判断值得推广

使用同一 DeepSeek 模型与推理参数、相同工具和样本、相同执行预算。分别运行 Native、PTC 并发 1、PTC 并发 4。后两组用于区分“少请求模型”和“工具并行”各自的收益。各组分开记录冷、暖缓存与首次发现成本，随机交替运行。并发正确性由独立测试证明，性能收益由端到端测量证明。

- 每组至少做 3 类任务各 20 个配对实例，覆盖一次已知路径读取、多个已知文件独立读取、列目录后筛选并读取。以固定答案和结果覆盖率判分，检查截断造成的漏报。记录任务成功率、模型请求次数、总输入与输出 token、缓存命中、总费用、首个工具开始时间、Worker 启动时间、端到端 p50/p95、并发峰值、失败与取消原因。
- 建议试点门槛为权限越界、计数超限、漏审计、孤立历史和进程残留均为零。复杂任务成功率不低于 Native，且模型请求中位数至少减少 1 次或端到端 p50 降低至少 20%，复杂任务平均费用和 p95 延迟各不超过基线 110%。样本不足或结论不稳定时扩大样本，不能据此全局启用。单工具组单列以判断启动和 SDK 成本。
- 回退时停止新程序准入，取消并排空已启动项，恢复模板 `native` 或关闭部署开关，按配置生效方式启动新会话。历史只读回放，保留诊断事件，不重跑程序。若已部署新程序集，按 [Guardian 运行手册](../13_runbooks/Desktop-Guardian.md) 执行外部恢复并核对健康状态。配置独立恢复，禁止通过回滚数据库清除历史。

### 9.3 扩展顺序

1. **只读试点。** 首个交付物是能脱离宿主运行的组件验证包。用假读工具、一个独占工具和真实隔离 Worker 证明并发、顺序、取消与输出边界。随后跑真实授权链和只读样本对照。
2. **日常代码分析。** 补齐可写工作区中的安全只读句柄、结构化检索和分页，加入 `search_grep` 等工具。逐项验收工作区约束、稳定输出和真实吞吐量。保留按模板退回 Native 的能力。
3. **有副作用的工具。** 先实现逐项审批、写效果记录、幂等与崩溃后的核对。以“读 A、读 B、修改 A、再读 A”检验独占屏障、审批对象和修改后状态。没有可靠效果凭据的调用维持禁用。浏览器、终端、外部插件及子代理各有独立的资源和权限模型，分开评审，不通过扩大通用白名单一次放开。
