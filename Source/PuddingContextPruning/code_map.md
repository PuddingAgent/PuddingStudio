# PuddingContextPruning CodeMAP
> 源指纹: *.cs=4-4940b7e8b8fc, *.csproj=1-8a44d44efd83 · 条目数: 5 · 最近整理: 2026-10-23

> 职责：**在花钱的 LLM 摘要之前，用零 LLM 的确定性手段先把载荷压下来**——去重、首尾摘要、参数截断，压不动就整份回退。
> 边界：只引用 `PuddingCore`（`ChatMessage` / `ToolCall` / `ChatRole` / `LlmTextPart`）；**不引用** `PuddingRuntime` / `PuddingHost` / `PuddingPlatform` / `PuddingCodeIntelligence` / `PuddingCodeIndex`（`ProjectReference` 只有一条，编译期强制）。
> 命名空间：`PuddingContextPruning` · 状态：S1–S5 已完成（S5：`PuddingRuntime.LlmRequestBudgetGuard.Prepare` 在**输入已超限时**、首次 `CaptureLlmRequest` 之后、删消息之前消费；未超限一律不跑 —— 改写历史会让 warm prefix 失效，省下的量远不够回本。默认开启，`deterministicPruneEnabled=false` 逐字回退旧行为）

## 定位

`ContextBudgetManager` 是 `internal` 的，本组件**不**复用它的记账口径，自带 `ITextTokenCounter`；
两者数字不必相等——本组件只关心「这次改写值不值得」的相对判断（见 §不变量 4）。

## 关键文件

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `DeterministicPayloadCompaction.cs` | 零 LLM 确定性剪枝：去重→首尾摘要→参数截断→准入地板 | `DeterministicPayloadCompaction` | `DeterministicPruneOptions.cs` | 策略顺序不可交换；回收量不足即整份回退，no-op 必须返回入参列表同一个实例 |
| `DeterministicPruneOptions.cs` | 剪枝阈值与启用开关，附 fail-fast 校验 | `DeterministicPruneOptions` | `DeterministicPayloadCompaction.cs` | 默认值即冻结合同，改动会改变生产行为 |
| `PruneOutcome.cs` | 剪枝只读结果类型：原因与统计 | `PruneNoOpReason`、`PruneStats`、`PruneOutcome` | `DeterministicPayloadCompaction.cs` | `Changed` 必须等价于 `NoOpReason == None` |
| `TokenCounting.cs` | 组件自带的 token 计数口径 | `ITextTokenCounter`、`CharacterRatioTokenCounter`、`PruneTokenMath` | `DeterministicPruneOptions.cs` | 与 `ContextBudgetManager` 数字不必相等，只用于「这次改写值不值得」的相对判断 |
| `PuddingContextPruning.csproj` | 叶子工程：仅引用 `PuddingCore` | `—` | `PuddingCore` | 只允许一条 ProjectReference；不得引用 Runtime/Host/Platform/CodeIndex |

## 不变量（改代码前先读这一节）

1. **受保护尾部不可改**：`tailStart = Count - ProtectedTailMessages`，且若 `messages[tailStart].Role == Tool` 就继续向前回退——否则会把一次工具调用和它的结果劈开，模型会收到「有结果没调用」的坏序列。
2. **配对不断**：`Assistant.ToolCalls` 的 `Id`/`Name` 在截断参数时原样保留，只裁 `ArgumentsJson` 的中间段；`Tool` 消息的 `ToolCallId` 从不改写。
3. **确定性**：不读时钟、不用 `Guid`、不依赖哈希遍历顺序——相同输入必须产出逐字节相同的结果（用例 `Two_Calls_On_Equal_Inputs_Produce_Byte_Identical_Output` 锁死）。
4. **reclaim 地板**：回收量 `< MinReclaimTokens` 或 `< 剪枝前总量 × MinReclaimRatio` 时**整份回退**。回退不是保守，是保护前缀缓存：为省 300 token 去重写整个前缀，下一轮缓存命中率掉下来的代价更高。
5. **入参不可变 + 实例身份**：入参列表与其元素永不被修改；任何 no-op 路径（含地板回退）都返回**入参列表的同一个实例**，改动时元素一律复用旧引用。`PruneOutcome.Changed => NoOpReason == None`。
6. **跳过不可逆内容**：`System` 消息、`IsContextSummary` 的摘要消息、带 `ContentParts` 的多模态工具结果一律不碰。
7. **无副作用**：不写盘、不读配置、不打日志、不发网络请求——纯内存变换，可任意重放。
8. **去重键不得用逐字比较**：宿主 `ToolResultContextPolicy` 的 bounded 预览内嵌**每次调用都不同**的 `toolCallId`/spill 路径，逐字分组会恒为零命中。必须优先用 notice 里的 `content_sha256` + 去 notice 正文作键；解析失败**退回逐字比较**（宁可不合并，不可误合并）。

## 策略顺序（不可交换）

去重（相同 tool + **相同内容指纹**只留最新一份；指纹 = 可解析出 `content_sha256` 时「哈希 + 去 notice 正文」，否则退回逐字比较；旧份替换为带 `toolCallId` 指针的说明）→ 首尾摘要（超 `MinToolResultChars` 保留头 `ToolResultHeadChars` + 尾 `ToolResultTailChars`）→ 参数截断（超 `MinToolArgumentChars` 保留头 `ToolArgumentHeadChars`）→ 准入地板。
所有改写文本都以 `[deterministic-prune] ` 开头，便于在会话里反查与统计。

## 触发时机（经济性约束，改接入点前必读）

本组件**不是**每轮都该跑：改写历史会让整段 warm prefix 缓存失效一次，成本是 `prompt × (miss − hit)`，
而每省 1 token 只赚 hit 价。按真实计量（2026-10-23，prompt≈87k、hit 86%、单价 0.1076/0.0400 元/M）
盈亏平衡点是 `R* ≈ 147,000 tokens`，而单条 bounded 预览最多省 ~1,515 tokens（差 97 倍）。
⇒ 只在**本轮已超限**（本来就要删消息/驱逐载荷、前缀必然作废）时调用，且必须在删消息之前。
详见 `Docs/00_changelog/2026Year/10/2026-10-23-剪枝触发位置后移到超限分支.md`。

## 测试

`Tests/Pudding.Core.Tests/PuddingContextPruning/`：32 例 = 行为 20 + 配置校验 9 + 边界 3。
边界断言（S4）：探测器自检 + 进程实际加载程序集 + `*.deps.json` 依赖闭包三重校验，临时加一条反向引用即取红。

## 变更记录

见以下 changelog（修改日志不进 code_map）：
- `Docs/00_changelog/2026Year/10/2026-10-23-零LLM确定性载荷剪枝接入宿主.md`（S5 接入）
- `Docs/00_changelog/2026Year/10/2026-10-23-剪枝去重键改为内容哈希归组.md`（去重恒零命中修复）
- `Docs/00_changelog/2026Year/10/2026-10-23-剪枝触发位置后移到超限分支.md`（经济性：只在本轮超限时跑）
