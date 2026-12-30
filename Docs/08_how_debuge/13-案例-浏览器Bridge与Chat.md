---
title: 案例：浏览器 Bridge 与 Chat
author: hyfree
date: 2026-10-02
last_reviewed: 2026-12-30
status: active
description: 2026-08-23 新增。Desktop 设置页新增「调试模式（开发者）」卡片，启用并重启 Core 后：
categories: [docs, how-debug]
tags: [案例, 浏览器, how_debuge]
related_docs: [Docs/08_how_debuge/README.md, Docs/12_features/浏览器发现契约与配套部署修复方案-2026-10-18.md, Docs/14_reports/浏览器发现契约阻塞代码审阅-2026-10-18.md]
related_files: [Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs, Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs, Source/PuddingPlatform/Services/AgentChat/AgentConversationProjectionService.cs, Source/PuddingPlatform/Services/AgentChat/AgentRunProjectionService.cs]
slug: how-debuge-13-案例-浏览器bridge与chat
draft: false
---

# 案例：浏览器 Bridge 与 Chat

## CLI 同伴一直在等其他人空闲

- 在对应会话、轮次的 `conversation_events` 中筛选 `cli.hub.call`，按 `payload.method` 查看 `hub_list_peers` 与 `hub_set_wait` 的调用时间。统计请求时只计 `outcome=requested`。日志不记录等待参数。也可用同轮 `tool.call.requested` 对照 CLI 工具名，避免两类事件重复计数。
- `hub_list_peers` 的 `status` 仍由平台判定。连续三次读到同一组忙碌同伴且每两次间隔不足六分钟，会返回 `coordination_hint`。同伴的 `activity=polling` 只说明重复查询。一次查询可见多名同伴，不能由此断定具体等待对象。
- 确有依赖时用 `hub_set_wait({"waiting_for":"同伴完整ID"})`，只对本轮可见且忙碌的同伴登记。对方会看到 `activity=waiting`、`wait_seconds` 和 `waiting_for_you=true`。只有目标也在查询者可见范围内或就是查询者本人时，才会返回 `waiting_for`。
- 若可见范围内的登记构成包含自己的环，检查 `wait_cycle` 与 `coordination_hint`。最后登记的一方应停止查询、说明阻塞并结束本轮。其他人按原分工完成能独立执行的部分。禁止用等待标记代替部署前的真实在途检查。
- 用 `hub_set_wait({"clear_wait":true})` 清除登记。等待记录在最后一次登记十分钟后过期，回合关闭或 Core 重启也会清除。无需靠定时器续期。登记只提供状态信息，不会代发消息、自动取消任务或订阅唤醒。

## 公告和空闲订阅没有触发

1. 同一工作区中有写权限的常驻智能体可用 `hub_board_put({"operation_id":"build-42","text":"我负责构建，其他人可以继续复核"})` 发布公告。每条最多 256 个 Unicode 码点且不超过 1024 个 UTF-8 字节。不要发布凭据、私信和敏感内容。只保留最近 64 条，同一发布者重试时复用操作编号。公告是协作资料，不授予权限。
2. 用 `hub_board_get({})` 读取，记下 `version`。后续传 `after` 只读增量。`truncated=true` 表示前面的记录已被淘汰。单纯发公告不会唤醒全员。
3. CLI 主会话要等同伴时可调用 `hub_subscribe({"event":"peer_idle","peer_id":"同伴完整ID"})`。同伴已经空闲时直接返回 `registered=false`。要等新公告时调用 `hub_subscribe({"event":"board_updated","after":42})`，将 42 换成已读版本，避免错过刚发布的消息。本人发布的公告不会触发自己的订阅。
4. 收到 `registered=true` 后正常结束本轮。对方可见 `subscribed_for_you=true`，订阅者空闲时 `activity=subscribed`。用 `hub_list_subscriptions({})` 查看，用 `hub_unsubscribe({"subscription_id":"订阅编号"})` 撤销。每个智能体最多 8 条，默认半小时，可传 `ttl_seconds` 设为 30 至 86400 秒。只需回信时沿用私聊，不必另外订阅空闲。
5. [事件处理器](../../Source/PuddingPlatform/Services/Studio/StudioHubEventWorker.cs)在公告写入和 CLI 回合关闭时复查。存在待处理订阅时，每 15 秒补查一次。发起轮必须成功，原主会话无在途命令，账号、工作区及 CLI 绑定仍有效。发起轮失败或取消、本人后续手动取消、订阅过期或失权，均不再续接。查 `chat_execution_commands.user_message_id` 的 `hub-event-` 前缀和 `metadata_json.source=hub.subscription`。每个订阅最多续接一次，通知轮不能续订。委派和受限派单不能开主会话订阅。
6. 连续读到相同忙碌名单或同一公告版本，第 3 次返回建议，第 5 次后该查询冷却 30 秒。查看 `cli.hub.call` 的 `RateLimited` 记录。发信、交接和订阅仍可用。不要用定时器继续空等。

## CLI 私信有回信，发起方没有继续处理

1. 在发起方的 `conversation_events` 找 `cli.peer.sending`，取 `correlation_id`。发送工具的 `accepted` 表示已受理。用这个编号匹配对方 `chat_execution_commands.user_message_id`，再按 `terminal_sequence` 核对终态。
2. 成功且有正文时，在原会话找 `user_message_id` 以 `cli-dm-reply-` 开头、`metadata_json` 中 `message_fabric_reply_to_message_id` 等于原请求编号的执行命令。同一请求只应有一条。原会话忙碌时会排队，检查前一轮是否释放执行租约。续跑的 `message_fabric_reply_expected` 为 `false`，结果留在原会话。
3. 失败、取消、空结果只产生通知。旧版已显示的回信也不会自动补跑。若成功回信缺少执行命令，检查对方的 `reply_projected_at`、`reply_projection_status` 和 Core 日志中的 `Reply projection rejected` 或 `Reply projection retry pending`。核对原会话、发信记录与双方的当前访问权限，不要手动清除投影标记。
4. 私信直派卡送验时，核对当前指派是否有 `direct:` 绑定、认领的会话和运行编号是否一致。执行者先用 `task_comment(deliverable=true)` 交付，重新查卡后用 `task_submit_verification` 送验。只登记协作权限不能送验。若客户端显示拒绝且没有对应的 `cli.hub.call`，先检查客户端的工具选择和审批记录。

## CLI 已继续执行，聊天里看不到触发它的来信

- 用原会话的 `turn.accepted.userMessageId` 匹配 `ChatMessages.message_id` 和 `chat_execution_commands.user_message_id`。受理事件没有正文。已收到 `cli-dm-` 或 `cli-dm-reply-` 开头的编号时，检查界面是否重新拉取了该会话，及返回的发信人与正文。
- 分别从侧栏和带 `sessionId` 的链接打开同一个主会话。若只有直达链接漏掉来信，检查事件流是否先于会话快照建立。快照加载完成后，只有工作区、智能体、主会话编号均与当前选择一致时，才应把该连接上的主消息交给聊天客户端处理。
- 若来信在排队，比较消息的 `CreatedAt`、上一轮的 `completed_at` 与本轮的 `started_at`。消息可以先于上一轮答案落盘。查看历史接口是否按输入编号补齐了 `turnId`，再核对卡片与下方执行过程的轮次是否一致。无执行命令的通知仍按到达时间显示。

## 反重力已输出正文，刷新后看不到回复，下一条消息待认领

1. 在 `logs/system/pudding-*.log` 按会话查 `SubmitTurn`、`AcceptStore`、`StartRun` 和 `Terminal`。对照 `chat_execution_commands` 的会话和回合。上一条仍为 `running`、下一条为 `pending` 时，先排查占用会话的上一轮，避免重发。
2. 只读检查该回合的 `conversation_events`。按 `toolCallId` 配对工具请求与完成、失败事件。即使已经收到 `message.content.appended`，仍可能有更早的工具没有返回。核对本轮的 `cli.tool.decision` 和进程父子关系，区分等待授权、命令阻塞和模型生成。
3. Windows PowerShell 中，双引号内用反斜杠转义双引号可能让 `rg` 把后续路径当作搜索表达式的一部分，转而等待标准输入。用单引号包住表达式并显式给出目录，例如 `rg -n 'TaskStatus\.Assigned' Source/`。处理存量阻塞前核实会话、进程路径、启动时间、命令和只读性质。仅停止确认卡死的搜索子进程，再核对工具结束、原回合终态和下一条启动记录。
4. 静默超过五分钟时，按会话、回合和运行编号共同核对 `execution_runs` 中的状态与租约。有效运行仍应保留已输出的正文、停止入口和忙碌状态。续租不更新内容时间，不代表工具有进展。其他回合的有效租约不能让旧输出重新出现。

## 重启后发送失败，重试仍立即失败且失败卡没有原因

先区分消息是否已被服务端受理：按会话检查 `chat_execution_commands` 与 `ChatMessages` 的有界尾部。
如果没有对应命令，前端却有失败卡、用户气泡仍显示“发送中”，应查发送事务与游标准备，而不是先归因于模型或 Browser Bridge。

- `useSessionEventConnection` 的 `connectionRequestRef.promise` 只应合并正在进行的快照请求；完成、失败或抛异常后必须释放。
  否则 Core 重启期间的一次失败会永久复用，Core 恢复后同会话的重试也不会重新请求快照。
- 浏览器诊断事件 `chat.sse.cursorPreparationFailed` 与 `post.streamCursorPreparationFailed` 表示发送前失败；
  保留权威游标门禁，不能退回 0 回放全部历史来绕过失败。
- `useMessageSend` 失败路径必须把原因写入 `assistant.executionError` 并更新用户消息状态；
  `MessageRow` 将该字段传给 `AgentMessageBubble`，保证无正文、无工具事件时也能显示原因。

验收需覆盖“准备失败/抛异常 → 同会话重试成功”、并发请求合并及切换会话的迟到请求隔离。
缺少浏览器当时的请求证据时，不能仅凭截图断言第一次失败是 401、超时或断网。

> 本文档是 [How-Debuge 调试与诊断手册](README.md)（主索引）的主题分册，由原根目录 `How-Debuge.md` 于 2026-10-02 按主题拆分而来。
> 新增本主题的经验请直接追加到本文件；跨主题内容请回到主索引选择分册。

## 11.34 PuddingDesktop 调试模式（源码前后端 + 80 端口反向代理）

2026-08-23 新增。Desktop 设置页新增「调试模式（开发者）」卡片，启用并重启 Core 后：

```
Desktop(127.0.0.1:80) ──后端前缀(/api /swagger /health /healthz /metrics /assets /connectors /session-events)──> Core(源码构建, 8080)
                    └──其余路径(SPA fallback: /admin/xxx 无扩展名 → /admin/)──> 前端 dev server(pnpm start:dev, 8000)
```

- 后端：`dotnet build Source/PuddingAgent/PuddingAgent.csproj` 后以 `bin/Debug/net10.0/PuddingAgent.exe --desktop-child` 启动（Development 环境），监督/Ready 握手/健康检查/优雅关停全部复用现有 CoreProcessSupervisor。
- 前端：`cmd /c pnpm run start:dev -- --host 127.0.0.1 --port 8000`（cwd=Source/PuddingPlatformAdmin；node_modules 缺失时先自动 `pnpm install`）。
- 代理：Desktop 内 `DesktopReverseProxy`（HttpListener，`Source/PuddingDesktop/Debug/`），SSE 逐块 Flush 转发，WebSocket（HMR）全双工中继；路由语义与 dev-up.py 的 Python 代理逐条对齐。
- Workbench WebView2 导航到 `http://127.0.0.1/admin/`（代理），不再直连 Core；Storage/Browser Bridge/健康检查仍走 Core 真实地址。

### 开启方式

1. 系统设置 → 调试模式（开发者）→ 勾选启用，可编辑仓库根目录（留空自动向上解析）、前端端口（8000）、反向代理端口（80）、两个超时；保存。
2. 点「重启 Core」。配置持久化在 `%LOCALAPPDATA%\Pudding\desktop.json` 的 `debug` 节（`debug.frontendWorkingDirectory`/`debug.backendProjectPath` 可手改覆盖自动推导）。
3. 浏览器访问 `http://127.0.0.1/admin/user/login`（80 端口统一入口），前端改动 HMR 即时生效。

### 端口互斥（必须先停止 dev-up）

代理 80、前端 8000 与 dev-up 管理的端口完全冲突；同一 DataRoot 也禁止两个 Core 同时访问数据库。调试模式前先 `python dev-up.py --down`。

### 日志与错误位置

| 位置 | 内容 |
|---|---|
| 运行中心「最近 Core 输出」 | `[build]` 后端构建输出、`[Debug]` 调试组件启动、`[frontend]` 前端 stdout（FrontendDevSupervisor 环形缓冲，进程失败时错误信息自带最后 40 行） |
| 状态机 | 新增 `DebugFailed` 状态（红点 + 「调试组件失败」），构建失败/pnpm 失败/80 被占都会进入 |
| DesktopDiagnosticLog | `DebugProxyLoop`/`DebugProxyRequest`（代理请求级异常） |

### 常见症状

- 调试代理无法监听 127.0.0.1:80 → dev-up 的 Python 代理或 IIS 占用；`dev-up.py --down` 后重启 Core。
- DebugFailed 且错误带 `exit code` → `dotnet build` 失败，看运行中心日志尾部 `[build]` 行定位编译错误。
- DebugFailed 且错误带 `pnpm` → pnpm 不在 PATH，或 install/启动失败，错误自带前端日志尾部。
- 页面 502 `Proxy error` → 上游（Core 或前端 dev server）未就绪或已退出；Core 起来前 /api 短暂 502 属正常。
- HMR 不生效 → 确认页面确实经 80 端口访问（WebSocket 需经代理中继），而不是直连 8000。

## 11.35 DeepSeek 缓存命中率日报与 miss 归因（>99% 验收）

验收口径见《上下文Token效率缓存命中与分级压缩优化设计方案》§15.3：连续 7 个完整自然日、按 Token 加权总命中率
`>99%`；单日输入 ≥10M 的模型分组各自 `>99%`。日常检查直接运行：

```bash
python TestScripts/deepseek-cache-hitrate.py            # 最近 7 天逐日/分模型/归因/Top miss
python TestScripts/deepseek-cache-hitrate.py --days 3   # 短窗口
```

要点：
- 总量与命中率一律以 `llm_gateway_usage_events` 为准（与服务商账单对账，覆盖 ~99.8%）。`TokenUsageEvents`
  只用于归因：`PrefixChangeReason` 取值含 `session_rehydrated`（进程重启/内存会话过期后重水合，2026-08-25 起）、
  `system_prompt_changed`、`tool_spec_changed`、`memory_changed`、`few_shot_changed`、`prefix_hash_changed`。
- 归因桶规则：无 reason 的请求按 `miss/输入` 分为 full-rebuild（≥80%）、half-rebuild（40–80%）、partial
  （10–40%）、incremental（<10%）。incremental 是健康底噪；full/half-rebuild 桶占比升高说明重水合或窗口
  重建回潮。
- Top miss 表定位到具体会话后：`session_rehydrated` 或凌晨/早晨时段的大 miss 属于 provider 缓存过期后的
  重水合全量重传，检查水合预算（`runtime.execution.json` → `context.reassembly`）；白天成对出现
  `system_prompt_changed`/`tool_spec_changed` 属于前缀漂移，查 `composition_snapshot` 指标与 L1-TOOLS 层。
- 委派视觉（`vision-helper:{sessionId}`）与潜意识（`subconscious:{sessionId}` / `subconscious-memory`）调用
  是独立 sessionId，其结构性低命中不应计入主会话前缀漂移；报表第 3 节按 reason 分组时它们自带桶。

## 11.36 Agent 可见新消息却继续执行上一轮请求

典型症状：Chat UI 已显示新的长用户消息，但 Agent 的第一段 reasoning 仍复述更早的短命令（例如继续
列任务）；用户会感觉 Agent “停留在上一轮”。不要只凭 UI 归因给前端，也不要只查 `ChatMessages`。

按同一身份链排查：

1. 从新用户消息取得 `conversationId/messageId`，关联 `Command → Turn → Run → Trace`；确认
   `turn.accepted` 的 `userMessageId` 正是新消息，而不是旧消息或 steering。
2. 查该 Trace 的上下文活动：水合 `history_count`、`agent.history.inject_secrets` 的
   `message_count/system_user_message_count`、最终 `agent.llm.prepare`。若 `turn.accepted` 正确且网关
   收到预期消息数，说明不是“前端没发出”或“Runtime 丢了整条请求”。
3. 比对当前 `ChatMessages.Content` 的长度/SHA-256 与水合历史；再按同一 session 比较 platform DB
   `ChatMessages.Id/CreatedAt` 最大值和 memory DB 中 `Source=chat_transcript` 的稳定 MessageId 高水位、
   `CreatedAt` 最大值。若 platform 已前进而 memory 停在数小时前，即使当前输入围栏存在，冷启动仍会把旧命令
   作为最近历史交给模型；这属于 canonical 转录冷水合缺口，不是前端丢消息，也不能归因于模型随机性。
4. 2026-08-25 起，实际 provider 输入必须含最后一个
   `[CURRENT USER TURN input_sha256=…]…[/CURRENT USER TURN input_sha256=…]`；typed `ContentParts`
   同样必须有带同一 hash 的首尾围栏。
   `agent.llm.prepare`（Streaming）或 `subagent.llm.started`（Buffered）应有
   `current_message_id/current_input_sha256`。secret injection、软压缩或硬预算裁剪若移除了围栏，
   Runtime 应在 provider 前抛出 `Outbound LLM history is missing the accepted current user turn`，而不是
   静默发送旧历史。

判定分支：`turn.accepted` 指向旧 ID → 查 Dispatcher/ExecutionRunCoordinator；ID 正确但门禁报错 → 查
ContextBudget/历史投影；围栏与 hash 均正确而模型仍答旧任务 → 查实际 gateway request/provider 响应，
但必须先排除 platform/memory 高水位差。新构建在 DB 历史水合前应记录
`Canonical transcript synchronized before DB hydration`；缺少该日志或同步失败后仍读取 memory DB 都是回归。
修复 Runtime 后必须重启 Core 才能验证，新源码不能由承载它的旧进程自证已加载。

还要检查两个时序不变量：

- 当前 user 虽已先写入 `ChatMessages`，但 provider history 中只能出现一次，且必须是带
  `[CURRENT USER TURN input_sha256=…]` 的版本。若同一正文同时出现无围栏 DB 行与围栏行，检查
  `ChatMessageRow.turnId/messageId → MessageEntity.Metadata → BuildContextFromDbSnapshotAsync` 的当前 Turn 排除。
- `turn.completed` 之前 assistant 可能尚未物化到 `ChatMessages`。Streaming 后处理不得用此时的 DB 快照覆盖
  已包含 assistant/tool 的 live history；如果下一轮又缺少刚完成的 assistant，检查 `TrimHistoryAsync` 是否记录了
  pre-projection DB 覆盖，或自动压缩后是否漏合并当前 live Turn。自动压缩后的 live 尾部必须从 opening/closing
  配对且携带 64 位输入 hash 的当前轮围栏开始；若围栏缺失却仍把最后一条历史 user 合并为当前轮，属于 fail-closed
  门禁失效，会重新激活旧指令。

纯图片消息的 `Content` 可以为空；排查高水位时同时看 `content_parts_json`。若 after-Id 查询只筛非空正文，
或者 canonical hash 只覆盖正文，图片轮会被静默跳过或互相误判为同源。

## 11.37 Agent Harness 适配、低效工具循环与首块等待诊断

模型反复猜工具名、把“无匹配”当失败或在完整子代理报告后继续一轮时，先区分 Harness 协议不匹配、
工具真实失败、Runtime 循环控制和 Provider 等待，不要只看最终 `tool_result`：

1. 日志 `[ToolInvocation] Harness compatibility adapted tool=A->B callId=...` 表示统一执行入口已把熟悉调用归一化；
   `tool.harness_compatibility` 指标可按 `requested_tool/canonical_tool/adaptation_kind/adapter_version` 聚合别名命中。
2. `rg/grep/findstr` exit code 1 且无缺失命令诊断是 `status=NoMatch`，不是失败；应改变 query/path，不能原样重试。
   exit code 2、`CommandNotFoundException`、`command not found` 仍是真失败。
3. `subagent.output_contract.completed` 表示模型已输出完整五段报告但漏掉 Runtime JSON 信封，Runtime 在无 native
   tool call 且非结构化输出时同轮收口；显式结构化 `CONTINUE/WAIT/FAILED` 不得自动完成。
4. LLM 慢先比较 `llm.rate_limit.wait` 与 `llm.stream.provider_first_chunk_wait`：前者高是本地 provider/model
   并发排队，后者高而前者低才是 Provider 建连/首块慢。`chat_stream` metadata 同时带
   `rate_limit_wait_ms/stream_first_chunk_wait_ms/first_chunk_received/stream_no_chunks`。
5. Windows 下**窄范围精确匹配**优先 `search_grep`；**全仓检索先走索引工具**
   （`code_symbol_search` / `code_explore` / `file_search`），需要全仓**文本**检索时用 `git grep -n`
   ——`search_grep` 有 **2000 文件枚举上限**，硬扫会得到 partial 覆盖或**假阴性**
   （详见本文件顶部「全仓检索别用 search_grep 硬扫」一条）。需要真实 Bash/管道时显式 `shell=wsl`。当前 WSL 不保证安装 `rg`，
   每个 run 最多探测一次 `command -v`，不得让 Agent 自动 `apt install`。
6. 相同 canonical 工具、相同参数且失败结果未变化时，第二次结果应带
   `runtime_status=execution_stalled`；之后原样调用应在 Agent Loop 内阻断，不再出现新的底层
   `tool.execution`。改变参数、错误结果发生变化或执行成功会重置指纹。若仍反复执行，比较
   `tool.call` 与 `tool.execution` 的 callId/参数 hash，确认运行进程是否已加载新构建。
7. 2026-08-26 新构建起，`TokenUsageEvents` 的 `agent_llm` 行由 Agent Loop 从
   `RuntimeExecutionIdentity` 直写 `ParentSessionId/SubAgentId/TurnRound/ToolCallCount/ToolNames`；不得再用
   session 名称里的 `-sub-` 推断角色。`TurnRound` 为零基轮号，展示轮数时加一。
8. `SubAgentManager` 不再写 `source_type=sub_agent:*` 的终态 Token 汇总；终态 usage 仍在 sub-agent run
   摘要中。分析部署前历史数据时，旧 `sub_agent:*` 行与逐轮 `agent_llm` 是重复口径，禁止相加；不修改
   历史库，按部署时间切片或只选 `agent_llm`。
9. `tool.call` 是 Agent Loop 调用事实，新构建同时覆盖 Buffered 和 Streaming；`tool.execution` 是统一底层
   执行事实。被 `execution_stalled` 预阻断的调用可以有 `tool.call`，但不应新增 `tool.execution`，二者差值
   是循环控制证据，不是遥测丢失。
10. Streaming 的 direct Token 行应早于对应 `usage.recorded` 投影出现；`ConversationProjector` 只在 direct
    行缺失时补记。若同一调用仍出现两行，比较 direct `sourceId=session:trace:round` 与 eventId 行的时间，
    再检查新构建是否确实先写 TokenUsage、后发布 usage SSE。fallback 的未知 `ToolCallCount` 应为 NULL。
11. 评估最近代码任务优先按已完成 `turn_id` 读取 `conversation_events` 的
    `tool.call.requested/completed`，按 `toolCallId` 配对；不能只依赖 `runtime_activity` 抽样。
    `terminal_wait` 外层成功仅表示读取成功，命令是否失败要看内层 `result.job.exit_code`、
    `command_failed`；检索无匹配须另行区分。用 `usage.recorded` 计数模型请求时，先核对同轮
    `invocationIndex` 唯一性；与 Token 账本不一致时分别报告，不能直接当成账单费用。
12. 区分两种终端开销：同一 job 多次短等待才是轮询循环；每个短命令一对 start/wait 是额外往返。
    `terminal_start` 默认最多收集 1000ms，`yield_time_ms=0` 可立即返回；先读 `job.status`，
    完成则直接消费退出码与输出，运行中才用 `terminal_wait(from_offset=output.next_offset)`。
    正常完成状态必须在输出排空后出现，避免只读到半份测试报告。排空超时仍以终端 Warning 为证据。
13. `shell(auto)` 在 Windows 上使用 PowerShell，`terminal_start` 使用 CMD；`cd /d` 前缀在
    PowerShell 会返回 `shell_syntax_mismatch`，应选择 `shell=cmd` 或把目录移到 `working_directory`。
    不要只更换后面的命令。CMD 的嵌套引号回归用 `echo "alpha beta" | findstr "alpha"` 检查。
    `git_status` 默认不返回忽略文件，诊断忽略规则时才显式设置 `include_ignored=true`。
14. 若模型以 `tool_calls` 结束但没有对应的 `tool.call.requested`，在系统日志按 Turn ID 找
    `[Coordinator] Start run=`，再按运行 ID 查 `[Ptc] Rejected tool batch`。这里的 `round` 从 1 开始。
    `Deferred` 表示整组常规工具都在授权目录内，但有定义尚未加载。`load` 只列出安排补载的正式名称。
    `Unavailable` 表示无法直接调用或自动补载。结合 `[AgentExec:ToolExposure]` 的可见数和淘汰数、
    `[AgentExec:ToolDiscovery]` 的加载记录、`search_tools` 回执的 `loaded_tool_ids` 判断是否曾加载。
    `MixedBatch` 表示程序未单独提交，`InvalidProgram` 和 `InvalidId` 分别表示程序参数或调用标识有误。
    整组操作均未派发。混合模式下 `correction=true` 表示已安排一次纠正，`answerOnly=true` 表示
    下轮只根据已确认结果回答。拒绝日志不含参数及未知名称，不能凭目录或历史回复推断被拒绝的具体工具。
15. 若已出现 `run_code` 的 `tool.call.completed`，先看该事件的 `error`，再按运行 ID 的
    SHA-256 大写十六进制值查 `<DataRoot>/runtime/ptc/audit/<摘要>.jsonl`。同一次运行可有多个程序，
    要按 `toolCallId` 对齐子项的 `RootCallId` 和外层的 `Id`。子项 `terminal` 的 `Status=0` 表示成功。
    若外层为 `Failed`，且 `attempted=started>0`、`failed=0`，说明工具均已成功返回，随后程序出错。
    对照外层 `finished` 的 `programFault` 和计数。旧记录缺少错误类别，程序摘要无法定位具体异常行。
    `UndefinedArgument` 和 `InvalidArgument` 表示某次调用的参数无法转成 JSON，该次请求未发送，
    不占用序号或预算。`UndefinedInspection` 和 `InvalidInspection` 表示 `inspect` 的展示内容无法转成 JSON。
    `Compile` 发生在执行前。`TypeError`、`SyntaxError` 等是运行时异常类别，不能据此断言出错的字段。
    混合模式的 `tools.call` 返回文本。工具约定返回 JSON 时解析一次，使用前检查必需字段。
    例如 `manage_tasks` 创建结果中母卡 ID 位于 `task.task_id`。可选展示字段缺失时可用 `null`，
    必需参数缺失时停止后续写入，先核对实际写入结果，再处理剩余步骤。
    例如建卡后查询看板，已有母卡时复用其编号。超时或尚未确认结束时，不能凭启动次数推断成功次数。

代码和单测通过只说明新构建可用；必须由进程外控制器重启 Core，再用新会话检查上述日志/指标和主、子代理
真实 smoke，才能证明当前产品进程已加载修复。

## 11.39 插嘴（Steering）已受理但 Agent 没有改变方向

插嘴不是取消：当前正在执行的工具调用或模型请求会自然结束，Runtime 在下一次 LLM 请求前注入；如果它在
可能成为最终回复的模型请求期间到达，新构建会在回复结束后的安全边界继续同一个 Turn。按以下证据链排查：

1. 前端检查 `chat.steering.submit/submitted/submitFailed`。`Enter` 是普通排队，`Ctrl/Cmd+Enter` 或本地队列
   闪电按钮才是插嘴；后端投递队列项不能直接转换，以免原投递和 Steering 重复执行。
2. 网络请求必须是
   `POST /api/v1/conversations/{conversationId}/turns/{turnId}/steering`，带 `X-Workspace-Id`。`202` 表示已写入
   Runtime 消费队列；`409` 表示 Turn 已终态或 Workspace/Agent 围栏不匹配。旧 workspace/session 路由的
   `404` 或 canonical 路由的 `501` 都说明当前客户端或 Core 仍是旧构建。
3. 查 `session_steering_messages` 的
   `steering_id/session_id/target_turn_id/agent_id/source_queue_item_id/status/consumed_round`：
   `pending` 长期不变说明 Runtime 未到安全边界或未加载新构建；`consumed` 说明已进入模型历史，不等于模型
   一定采纳指令。Runtime 只消费与当前 `RuntimeExecutionIdentity.TurnId` 精确匹配的行，旧库升级时无法绑定
   Turn 的历史 pending 行会被置为 `expired`，不得猜测后注入下一轮。同一 `source_queue_item_id` 的网络重试
   应返回相同 `steering_id`；若产生多行，检查是否绕过了 canonical Handler 或运行的是旧构建。
4. 日志链应依次出现 `[Steering] accepted`、`[SessionSteering] Consumed`、
   `[AgentExec:Steering] Injected`；若插嘴在最后一次模型生成期间到达，还应出现
   `[AgentExec:Steering] Continuing after ... late steering message(s)`。
5. `steering.injected` canonical event 和 `agent.steering.inject` activity 是实际注入证据；只看到 HTTP 202
   不能证明 Runtime 已消费。源码构建通过后仍需由进程外控制器重启 Core，再用新 Turn 做产品内 smoke。

## 11.40 本地待发消息在 Turn 结束后长时间仍显示“排队中”

先区分服务端排队与前端显示失真：只读比较 `conversation-open.activeTurn`、旧 `conversation.activeRun`
和 `message-queue` 的身份、状态、事件游标；同时按 executionId 查询 `agent_execution` 是否仍产生新工具调用。
压缩卡显示「等待切换」不能证明压缩死锁；以 `compaction-status`、同一 compactionId 的终态事件和提交日志为准。

若 `activeRun.status=running`、过程条目持续增长，页面却没有运行卡或停止按钮，检查三个边界：

- 心跳输入消息的 `status=succeeded` 只表示输入已落库，不能当作该 Turn 的助手完成态；其系统提示正文不得合并进助手答案。
- 消息列表与 Composer 必须消费同一个作用域快照；刷新后本地 messageId→turnId 表可能为空，停止/插嘴应使用快照的 `outputSnapshot.window.turnId`，不得替换为 runId 或 `compaction:*`。
- 压缩四类生命周期事件必须在主消息投影过滤前消费；空正文的终态卡也要经过列表合并与消息块生成。`skipped` 表示未替换上下文，不得呈现为已压缩成功。

现场保留接口响应和必要日志片段时不要输出认证 Token。先保存证据再部署；仅前端修复可用 Desktop
的受认证 `frontend/load` 接口热更新静态资源，避免终止用户正在执行的任务。部署后核对前端版本及资源哈希，
用只读浏览器检查运行卡与停止按钮；实际取消或插嘴会改变执行，不作为无副作用 smoke。

以下是旧本地队列实现的排查方法：

先用同一 `sessionId/turnId` 对齐 Runtime、Journal、Coordinator 和 Worker 的终态时间，再查下一次
`SubmitTurn`/首个 `llm_gateway started`。若后端已四层 `Completed`、期间没有第二次 Submit，但随后又在无
用户操作时突然发送，这是前端本地队列 drain 的唤醒问题，不是 Agent 仍在运行或后端排队。

`useMessageInteractionQueue` 的 drain effect 必须读当前 render 的 `turns`，并订阅
`pendingSendQueue`。`useChatState` 在队列 hook 之后才用 effect 同步 `turnsRef.current`；如果 drain 读
ref，终态 render 会看到上一帧 `streaming`，而 ref 同步本身不会触发下一次 render，最终表现
为等到轮询或无关 UI 更新才“碰巧出队”。回归测试应专门复现“队列 hook 先运行、外层后同步
`turnsRef`”的 effect 顺序，不得用人为的第二次 busy→idle 切换才使断言通过。

## 11.38 u1s1 Provider：模型列表正常但推理返回 403

`https://api.u1s1.io/v1/models` 使用账号 API Key 可以返回模型列表，不代表同一 Key 可以从任意 OpenAI
兼容客户端发起推理。2026-08-26 实测无 u1s1 客户端凭据的 `/chat/completions` 返回
`403 / u1s1_client_only`；u1s1 官方首页同时声明当前所有 Token 只接受来自 u1s1 客户端的请求。

排查时依次区分：

1. `/models` 非 200：检查 endpoint、账号 Key 和网络；不得在日志、终端输出或诊断包中回显 Key。
2. `/models` 为 200、推理为 `u1s1_client_only`：模型 ID、Bearer 和 OpenAI JSON 并非根因；当前 Pudding
   没有 u1s1 浏览器批准的设备凭据与逐请求签名合同。
3. 不要猜测私有 header、冒充官方客户端或复制其他设备凭据。只有 u1s1 发布稳定的第三方客户端合同后，
   才能在 provider-specific gateway 中实现；不能把签名逻辑塞进通用 OpenAI gateway。
4. 直接编辑 `D:\data\config\llm.providers.json` 后，当前 Core 的 `PuddingFileLlmConfigService` 不会自动
   重新加载；必须由进程外控制器重启 Core，再检查管理端 Provider/Model 列表。

## 11.41 长会话 Chat CPU、内存与 DOM 持续增长

浏览器任务管理器中的高 CPU/内存只能证明页面进程有压力，不能直接区分事件投影、React 提交、Markdown、
布局或 WebView2 旧资源。先部署明确的新前端构建，再用同一会话按以下证据链判断：

1. 开启 Chat perf 诊断，检查 `chat.executionFlow.incrementalFlush`。正常单 Agent 流式阶段
   `changedTurnCount` 通常为 1，`pendingEvents` 在帧后为 0；若每个事件都随历史 Turn 数增长，说明仍在运行
   旧的“全事件 × 全 Turn”投影路径或静态资源未更新。
2. 重复 replay/bootstrap 事件应只出现 `chat.event.duplicateSkipped`，不得同时出现新的 incremental flush。
   session 切换后索引 stats 应从当前会话重新累计，不能保留上一会话 turns/events。
3. 在 Elements/Performance 面板检查 `data-testid="turn-content-stream"`：单个超长 Turn 默认只挂载最新 40 个
   内容块；展开的 `activity-group` 默认只挂载最新 24 个行为节点。较早节点只在点击“加载较早”后渐进增加。
   若一打开就出现数百 `toolcall-row`，运行的仍是旧前端。
4. `data-testid="chat-message-viewport-content"` 的 `data-virtualized=true` 表示消息级 virtualizer 已启用。
   若单条 Turn 很重但仍卡顿，优先查 Turn 级窗口；若大量独立消息同时挂载，查 render weight 与 viewport 阈值。
5. React Profiler 中更新一个活动 Turn 时，历史 `MessageRow` 不应提交。若全部行一起 commit，检查是否又把
   全局 selector/revision 当成 MessageRow prop；正确实现传入本 Turn 的具体 Projection 对象并按引用比较。
6. 代码门禁：运行 `executionFlowProjectionIndex.test.ts`、`TurnContentStream.test.tsx`、
   `MessageRow.memo.test.ts`，再执行 `npm run build`。全量 `tsc` 若仍命中既有 Admin Shell/DevPanel 基线，需确认
   输出中没有本节涉及文件的新错误，不能把基线失败描述为通过。

## 11.42 子代理只有 Browser Tools 并连续 `browser_not_available`

`No authenticated Desktop connected` 只说明 Browser Bridge 当时无认证 Desktop；如果任务本应读文件，
不要直接把根因归结为“重连 Desktop”。按以下顺序对齐证据：

1. 从父会话 `spawn_sub_agent` 的 tool event 记录 `sessionId/turnId/runId/subSessionId/template_id/permission_mode/tools`，
   先确认父代理要求的能力和实际委派参数。
2. 读 `<workspace>/agents/<agent>/runs/<runId>/events.jsonl` 的第一轮 LLM 请求，以 function schema/
   `Total: N tools available` 为可用工具事实；提示词中出现工具名不等于 schema 可调用。
3. 汇总同 Run `tools.jsonl` 的 `tool/success/error/args_hash`。如果同类错误很多而 args hash 持续变化，
   说明精确 tool+args 重试跟踪无法止损，必须再查 Runtime 失败族熔断。
4. 沿 `BuiltInAgentTemplates -> SubAgentTool.ResolveTemplate/BuildChildCapability -> CapabilityPolicy.GetAllEffectiveToolNames
   -> ToolExposurePlanner -> LLM schemas` 追踪。Low 投影的权威是 V2 `DefaultToolNames + RequiresGrantToolNames`，
   不能用把 V1 `AllowedToolNames` 求并后的测试代替实际投影验证。
5. 全库搜索同全名 `BuiltInAgentTemplates`；它必须只存在于 PuddingCore。Host 本地同名类会让
   Host/UI 测试与 Runtime 分别看到两份策略，造成构建通过但产品行为漂移。
6. 查 `RuntimeControlService` 的 `windowErrorCount/sameFingerprintCount/trigger`。精确调用第二次由
   `FailedToolCallTracker` 转 `execution_stalled`；参数改变但 kind+component+归一化错误不变时，
   第 5 次应触发 `same_failure_fingerprint` 熔断。配置总量阈值必须小于等于内部保留容量。
7. Buffered 终止应归档为 Failed 并携带 `Session fuse triggered` 摘要；若只看到 Cancelled，
   检查 `OperationCanceledException` 分支是否在通用取消之前读取 RuntimeControl Faulted 状态。
8. 同一会话连续出现 `execution_protocol_error` 和 `A task was canceled.` 时，先查
   `<DataRoot>/logs/system/pudding-*.log` 中该会话首次报错之前的 `[RuntimeFuse] Triggered`。
   如果旧版本在读摘要和 `AgentPromptSnapshot.LoadAsync` 前后连续取消、没有模型或工具事件，
   核对会话是否仍为 `Faulted`。仅凭异常文字不能判定是熔断。旧版本触发保护的流式回合可能归档为
   `turn.completed`，需结合回执和日志判断。按 `turn.accepted` 的 `metadata.source` 区分心跳与用户输入。
9. 触发保护的工具回合应返回 `execution_stalled`。暂停期间新的用户回合应在加载上下文前返回
   `runtime_start_rejected`，心跳按原间隔延期。核对已生效的写入和重复失败的原因后，由有权限的用户
   在原会话单独发送 `/resume`，以 `[RuntimeControl] Session fault reset` 确认恢复。该命令不会创建
   Agent 回合或重放旧请求，也不能恢复已停止的会话。

源码修复后的最低回归：Core 模板/RuntimeControl 定向测试、Runtime 提示/参数变化失败族测试、
WebApi 模板单程序集测试、`dotnet build PuddingRuntime --no-restore`。当前运行中的 Desktop/Core 不会自动加载新 DLL，
必须由进程外控制器重启后，再用新子代会话检查它能否首先看到 `search_tools`、并发现/调用 `file_read`。


## 浏览器命令返回 invalid payload：先看层级，再核对配套构建

若多个工具报 `context.getInfo` 缺 `contextId/userDataDirectory/pageCount`，先沿 `RemoteBrowserRuntime.ExecuteAsync<T>` 的期望类型核对原始 Value 根节点：`{contexts:[…]}` 不是单个 context。不要以工具摘要是否显示某字段判断 wire 合同，也不要通过移除 required 属性消除症状。

诊断按三层保存最小脱敏证据：命令名与 operationId、预期 DTO 和实际根字段/类型；两侧协议修订与构建身份；外部控制器记录的实际可执行路径及加载模块 MVID/哈希。不要输出整段网页、Cookie、token 或用户数据目录。DLL 时间/长度不同只是线索；同批源码仍可能有生产者/消费者错配。

关闭或导航已派发后才解码失败，应先观察实际状态，不能自动重发。列页失败还要检查发现是否调用了逐页 page.getInfo，避免“无交页所以不能发现”的循环。先在隔离的 producer→wire→consumer 测试中复现，再修合同并成套部署；不直接覆盖运行中 DLL。

源码位置、复现证据与修复门禁见[本次审阅](../14_reports/浏览器发现契约阻塞代码审阅-2026-10-18.md)及[修复方案](../12_features/浏览器发现契约与配套部署修复方案-2026-10-18.md)。

## 截图 surface 异常、图片 detail 与坐标错位

若 ref 交互报 `A reference locator must carry the page version`，同时检查工具顶层 `expected_page_version` 与 Bridge 的 `page.locate.expectedPageVersion`：动作前查询丢版本也会在点击前失败。使用 `locator={kind:ref,value:...}` 配生成它的 snapshot/locate 的 `pageVersion`，不能另取当前版本冒充来源。快照 `nextCursor` 重复时检查解析后的索引是否进入 `BrowserReadingFormat.Compose`；它与扫描截断是两件事。`fields:["boundingBox"]` 为 null 时逐层检查 DOM → DesktopElementRef → BrowserElementDescriptor，不能据此认定 DOM 不提供几何。多匹配用已存在的 `locator.nth` 或收窄条件；同页切换用 `browser_tabs(action=activate)`，工具区折叠仍需用户展开。已分类的多匹配拒绝应报告原因，未知异常继续脱敏。

`ui surface failed (InvalidOperationException)` 只给出异常类型，不能据此断言 WebView2 不支持截图。先测无参数 `Page.getLayoutMetrics`：nullable `JsonElement?` 的 C# null 不匹配 `{ ValueKind: Null }` 属性模式，随后 `.Value` 会在真正调用 CDP 前抛异常；驱动必须将三种空值统一成 `{}`。

采集成功后核对实际 PNG/JPEG 字节的格式/宽高、请求 detail、回执宽高和 `LlmImagePart.Detail`。后者只能是 low/high/original/auto，出现 image/png 或 image/jpeg 表示把 MIME 误传为 detail。浏览器低清预览按最长边 512 等比例缩小，DeepSeek 服务端 detail 另有处理规则，参见[官方文档](https://api-docs.deepseek.com/zh-cn/guides/vision/)；JPEG quality 只改变编码质量，不替代 detail。须检查模型请求中真实图片部件及最终 detail，不能只读工具摘要。

页面滚动或显示缩放时，检查独立读取的 devicePixelRatio、页面 zoom、文档 CSS 裁剪原点和实际输出尺寸。点击与拖拽应将经过 observation 变换后的坐标交给驱动；只运行变换校验、随后仍提交原始图片坐标，会得到成功回执但点错位置。页面版本改变或图片格式/尺寸不符应拒绝签发观察。

定位器线名失败另查 `RemoteBrowserPageLocatorWireTests` 与运行中 Core 构建身份。源码修复后须成套重建 Desktop/Core 并退出旧托盘实例；进程重启时间和 DLL mtime 不能证明加载的是新代码。具体约束见 [ADR-097 D5/D9](../07_architecture/111ADR-097Agent浏览器控制一期闭环与单一执行链ADR.md)。

若截图报 deadline 随后 Bridge 断连，先检查浏览器页签和祖先工具区是否折叠。CDP 的合成截图可能等待可见帧，不能将此误判成网络断开；驱动应在不可见时快速返回可执行提示，并让取消令牌终止等待。Desktop 收包循环必须独立于串行命令 worker，否则长截图/等待连心跳和 Cancel 都收不到。最低复验是：折叠 → 截图明确失败 → context/list 和 tabs/list 仍可用 → 展开并选择页签 → 截图恢复。视觉测试使用本地随机图片编号，编号不能出现在 DOM 或模型提示中；模型必须从真实图片回答。
