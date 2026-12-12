# 本机 CLI 运行桥

| 入口 | 职责 |
| --- | --- |
| [ExternalToolRuntimeBridge](ExternalToolRuntimeBridge.cs) | 将受理回合交给驱动，按账号、回合和调用申请一次性授权。显式目录列举交由宿主按智能体权限自动裁决，写操作限定于分配的独立 Worktree。 |
| [HostedCliProcess](HostedCliProcess.cs) | 按操作接收公开正文增量与最终回执，支持有限退避、回执恢复、取消及进程树回收。 |
| [CliSessionRunner](CliSessionRunner.cs) | 绑定授权账号的主会话，按引擎与历史边界选择恢复或交接；为 Workflow 节点分配独立原生状态目录。 |
| [CliPeerConversation](CliPeerConversation.cs) | 将受理回合与可联系对象绑定，向驱动提供工作区通讯录、最近回信与单聊请求格式。 |
| [StudioCliRegistry](StudioCliRegistry.cs) | 按工作区、账号和稳定安装 ID 解析管理员授予的 CLI 与工具权限。 |
| [LocalCliDiscovery](LocalCliDiscovery.cs) | 从 PATH 和本机安装目录发现受支持的原生入口，读取版本，区分已安装与可运行。 |
| [驱动入口](../../Tools/StudioCliAgents/hosted-turn.mjs) | 复用 SQLite 回执协议，按安装类型适配公开 CLI 输出。 |
