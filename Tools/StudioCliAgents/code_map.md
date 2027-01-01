# Studio 本机 CLI 智能体

[启动入口](run.mjs)连接现有 Studio 外部 Agent API。每个连接绑定一个工作区、一个已签发的 Agent 身份和一个本机 CLI。

| 入口 | 职责 |
|------|------|
| [Save-Connection.ps1](Save-Connection.ps1) | 将 Studio 接入配置保存到当前 Windows 用户目录，以 DPAPI 保护 SK |
| [worker.mjs](worker.mjs) | 租约续期、收件箱游标、CLI 执行与终态回执的恢复 |
| [providers.mjs](providers.mjs) | 注册各 CLI 的程序、参数、输入编码及最终答复解析 |
| [process-turn.mjs](process-turn.mjs) | 启动独立 CLI 进程，以标准输入提交文本，处理输出上限、超时和中断 |
| [hosted-turn.mjs](hosted-turn.mjs) | 主聊天校验图片路径与类型，拒绝不支持图片的驱动。按操作编号传递公开正文增量，SQLite 仅保存最终回执，恢复时不重放增量 |
| [model-catalog.mjs](model-catalog.mjs) | 读取已绑定的 Codex、反重力模型列表，提供 DSH 内置模型选项，查询不创建对话 |
| [pudding-hub.mjs](pudding-hub.mjs) | DSH、Codex 与反重力 ACP 共用的回合级 stdio MCP。内部委派可同时挂载 `--assigned-tasks` 与 `--manage-tasks`，`--manage-agents` 仅限获授权的主聊。`--task-assignment` 限当前派单，独占只读诊断工具 `task_read_diagnostics`。已认领的派单和直派任务可用 `publish_artifact` 归档工作目录内的制成品。Core 逐次复核权限。 |
| [任务图文](pudding-hub.mjs) | 建卡、更新和留言共用 `images`，`read_image` 按卡补读，图片块与文字回执分离。 |
| [manage-agents.schema.json](manage-agents.schema.json) | `manage_agents` 管理常驻智能体和任务施工队的共用参数定义，常驻智能体用 `target_agent_id` 定位，创建重试复用 `operation_id` |
| [codex-turn.mjs](codex-turn.mjs) | Codex 新建或续接线程后，在提交首条输入前核对本轮 Hub 工具。就绪即继续，缺失时重载并限时复查。图片通过 localImage 引用只读副本。 |
| [session-turn.mjs](session-turn.mjs) · [acp-turn.mjs](acp-turn.mjs) | DSH 和反重力 ACP 的线程续接、状态目录及缓存采样。ACP 在确认图片能力后仅在内存编码图片。同伴来信需单独授权本机工具。ACP 即使在 `full` 模式也须经 Core 审批原生工具，拒绝操作后无正文时仅补一次文字答复。 |
| [ACP 协作工具发现](pudding-hub.mjs) | 挂载 Hub 时，新建和续接都要先核对本次 MCP 实际发出的工具名及回合管道。仅允许在首条输入提交前重连一次。 |

配置、启动和新增 CLI 的步骤见[接入手册](../../Docs/13_runbooks/Studio-本机CLI智能体接入.md)。
