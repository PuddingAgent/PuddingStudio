# 本机 CLI 运行桥

| 入口 | 职责 |
| --- | --- |
| [ExternalToolRuntimeBridge](ExternalToolRuntimeBridge.cs) | 将受理回合交给驱动，按 actor、回合和调用申请一次性授权。写操作限定于分配的独立 Worktree。 |
| [HostedCliProcess](HostedCliProcess.cs) | 就绪后交付输入、有限退避、按操作恢复回执、取消及进程树回收。 |
| [StudioCliRegistry](StudioCliRegistry.cs) | 按工作区、账号和稳定安装 ID 解析管理员授予的 CLI 与工具权限。 |
| [驱动入口](../../Tools/StudioCliAgents/hosted-turn.mjs) | 复用 SQLite 回执协议，按安装类型适配公开 CLI 输出。 |
