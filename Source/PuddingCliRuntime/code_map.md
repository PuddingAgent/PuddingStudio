# CLI 运行桥

| 入口 | 职责 |
| --- | --- |
| [ExternalToolRuntimeBridge](ExternalToolRuntimeBridge.cs) | 按账号、回合和调用申请一次性授权。主聊天的目录列举与项目文本读取分别交由宿主按智能体权限裁决，写操作限定于分配的独立 Worktree。 |
| [执行入口](HostedCliProcess.cs) | CliLaunch 按节点绑定选择 ICliTurnExecutor。[远程执行](RemoteNodeCliTurnExecutor.cs) 复用会话简报、流校验和审批回调，Core 保留会话与事件游标。 |
| [HostedCliProcess](HostedCliProcess.cs) | [驱动会话](CliSessionBrief.cs)承载选定模型与模型参数。按操作接收正文与过程帧，由 [CliStreamReader](CliStreamEvent.cs) 校验工具配对与流量上限。工具明细达到上限后仅传递限频的完成摘要。回执恢复不重放实时增量。 |
| [会话简报](CliSessionBrief.cs) · [Hub 入口](../../Tools/StudioCliAgents/pudding-hub.mjs) | 主聊和内部同伴来信可使用看板，智能体管理单独授权。MCP 与 ACP 共用工具名单。系统派单回合限当前卡的认领、留言、交付与送验。 |
| [主聊插话](ExternalToolRuntimeBridge.cs) | 可见工具结果和下轮简报共享待投递消息。原生权限确认不会消费插话。 |
| [会话维护](CliSessionMaintenance.cs) | 与运行器共用会话锁，只根据已完成回执回收过期绑定。保留的持久绑定由 SQLite 收缩空闲写入日志。 |
| [CliSessionRunner](CliSessionRunner.cs) | 按工作区、账号、智能体和主会话隔离原生线程。同驱动、同目录默认续接，只补公开消息和简报增量。中断后由 [CliNativeThread](CliNativeThread.cs) 在当前代目录核对 Codex 和 DSH 线程。Workflow 节点和同伴回合使用独立原生状态目录。普通来信可补上轮答复，回信续跑只补对应请求，不继承主会话历史。 |
| [CliPeerConversation](CliPeerConversation.cs) | 将受理回合与可联系对象绑定，向驱动提供工作区通讯录、最近回信与单聊请求格式。 |
| [StudioCliRegistry](StudioCliRegistry.cs) | 按工作区、账号和稳定安装 ID 解析管理员授予的 CLI 与工具权限。旧 Codex 商店路径消失时仅接受同一包、架构及发布者的已注册新版本。 |
| [LocalCliDiscovery](LocalCliDiscovery.cs) | 从 PATH 和本机安装目录发现受支持的原生入口，读取版本，区分已安装与可运行。 |
| [驱动入口](../../Tools/StudioCliAgents/hosted-turn.mjs) | 复用 SQLite 回执协议，按安装类型适配公开 CLI 输出。 |
