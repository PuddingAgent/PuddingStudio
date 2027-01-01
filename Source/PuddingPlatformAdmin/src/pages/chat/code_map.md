# PuddingPlatformAdmin / src / pages / chat 代码地图

> 上级索引：[pages](../code_map.md) · 定位：Chat 核心工作台，按「客户端拉取/流 → 运行时状态 → 投影索引 → 虚拟化视口 → 组件呈现」分层。

## 核心入口与分层目录

| 路径 | 职责 | 关键入口 / 约束 |
|------|------|-----------------|
| [index.tsx](index.tsx) · [types.ts](types.ts) · [styles.ts](styles.ts) | Chat 页面入口、类型定义与样式 token | [agentMainSessionSelection.ts](agentMainSessionSelection.ts) 负责主会话路由选择。入口拒绝将 `tchat-` 标识传给主会话，切换账号或工作区时先卸载旧页面并重查权限 |
| [rules/](rules/index.ts) | 会话目标键、游标、错误分类、回合终态与文本清理 | 只依赖 ECMAScript 标准库 |
| [surface/](surface/code_map.md) | [主窗](components/ChatMain.tsx) 的受控 full 视图与独立绑定视图共用[订阅生命周期](surface/session/sessionStream.ts) | [消息列表适配](components/SurfaceMessageList.tsx) · [头像和状态](components/AgentAvatarBadge.tsx) |
| [studio/](studio/code_map.md) | Chat 任务与工作流 | 会话内编排预览、运行进度与人工确认 |
| [references/](references/) | 文件引用与用量估算 | [资源与行段](references/resourceRef.ts)、[按版本读取](references/fileTreeApi.ts)、[会话引用草稿](references/useReferenceDrafts.ts)与[上下文管理器](references/ContextManager.tsx)。发送前校验原根与版本，只使用已脱敏的引用内容 |
| [runtime/](runtime/) | 会话生命周期、消息/输入/状态 Store 与明细水合调度 | [主窗 SSE 连接](hooks/useSessionEventConnection.ts) · [messageRuntimeStore.ts](runtime/messageRuntimeStore.ts) · [detailHydrationScheduler.ts](runtime/detailHydrationScheduler.ts) |
| [projections/](projections/) | Canonical 事件归约与交错内容流投影（ADR-079） | [内容存储](projections/turnSurfaceStore.ts) · [执行流索引](projections/executionFlowProjectionIndex.ts) · [消息投影](projections/messageProjection.ts) · [内容块](projections/turnContentBlocks.ts) |
| [viewport/](viewport/) | 虚拟化消息视口运行时与渲染权重计算 | [useMessageViewportRuntime.ts](viewport/useMessageViewportRuntime.ts) · [executionFlowRenderWeight.ts](viewport/executionFlowRenderWeight.ts) |
| [components/](components/) | 主对话区（`ChatMain`）、侧栏（`SessionSidebar`，含「MCP 共享」入口唤起懒加载 `QuickSettingsModal`）、Goal/评审面板、余额与 CLI 额度徽标、子代理 Dock | 纯展示面板不自行发起请求或订阅事件 |
| [压缩卡片](components/CompactionCard.tsx) | [日志对比抽屉](components/CompactionLogDrawer.tsx) | [整理事件](hooks/useCompaction.ts)保留源会话，原文只在打开抽屉后按需读取，不写入时间线 |
| [新建向导](components/AgentCreateDrawer.tsx) | 支持内置大模型 / 本机 CLI / MCP 外部接入复用 `McpBindingCreatePanel`。[场景预设](components/agentCreatePresets.ts)联动渠道信任、审批、工具与委派，高级设置只读展示继承的工作目录 | 仅管理员可启用 Chat 页面信任和完全访问。受限影响在提交前展示 |
| 资料卡（`AgentProfilePopover`，含 agy 额度与刷新）与快捷编辑 | `mcp.*` 复用 `McpBindingEditorPanel` | 共用[管理权限开关](components/ManagementGrantSwitch.tsx) |
| 输入器（`IntentConsole`/`ComposerTextInput`） | [按需展开的更多操作](components/ComposerMore.tsx) | [当前动作与计时](components/ComposerProgress.tsx)（[快照与时间线取值](components/composerActivity.ts)） |
| [hooks/](hooks/) | 会话控制、按住说话（`useHoldToTalk`）、云端语音 ASR/TTS 播放、余额与 CLI 额度（`useProviderBalance`/`useCliQuota`）、轮次结束刷新信号（`useTurnCompletionSignal`）与评审只读 Hooks | 焦点在可编辑区时不接管 Space；TTS 同一时刻共享唯一播放任务 |
| [client/](client/) · [connection/](connection/) · [transport/](transport/) · [outbox/](outbox/) | 对话 API 客户端、连接状态、传输适配与发送队列 | [离线消息](outbox/commandOutbox.ts)仅在原账号进入原工作区且可写时重发，缺少账号标记的记录不重发 |
| [integration/](integration/) | [shellBridge.ts](integration/shellBridge.ts) 封装 WebView2 消息，[folderPicker.ts](integration/folderPicker.ts) 请求原生目录选择 | 按请求 ID 匹配确认和结果，分别限时等待，结束或中断时清理监听 |
| [markdown/](markdown/) · [panel/](panel/) · [documents/](documents/) · [sideArtifact/](sideArtifact/) | [MarkdownBlock](components/MarkdownBlock.tsx) 为[共享渲染](../../components/markdown/RichMarkdown.tsx)注入交付物、面板、语音和图表扩展 | 聊天专属交互留在页面层 |
| 文档与侧边产物 | [deliverableLinks.ts](documents/deliverableLinks.ts) 在消毒前标记本地路径 | [DeliverableProvider](documents/DeliverableProvider.tsx) 优先在工作台副栏打开文件，其他场景使用[可调宽抽屉](documents/PreviewDrawer.tsx)，与独立窗口共用 [PreviewContent](documents/PreviewContent.tsx) |
| [reducer/](reducer/) · [state/](state/) · [domain/](domain/) · [presentation/](presentation/) · [utils/](utils/) · [uiSubmission/](uiSubmission/) · [classifier/](classifier/) · [perf/](perf/) | 状态归约、展现映射、计费展示适配器（`providerBilling.ts`）与性能辅助 | — |

## 关键不变量

- **智能体通讯录**：[侧栏](components/SessionSidebar.tsx)的[目录树](components/AgentDirectory.tsx)按工作区保存折叠偏好。目录行右键菜单与行尾「⋮」共用同一组目录操作；智能体行与目录行可拖拽到目录（或分组标题=根级）归档。宽屏收起时平铺常驻智能体头像。手机端收起后由顶栏菜单打开抽屉。
- **未送达消息**：[检查入口](components/DeliveryCheck.tsx) 按需读取当前会话的投递记录，允许复制原文，不自动重发。
- **单一投影流**：`TurnSurfaceStore` → `ExecutionFlowProjectionIndex` → `MessageViewportRuntime` → 交错内容流；实时归属优先 `window.turnId`，同回合仅最新助手消息接收完整投影。
- **终态保真**：用户行空占位不代表助手完成；终态按 `messageId` 保留回复后再切换活动 Turn。
