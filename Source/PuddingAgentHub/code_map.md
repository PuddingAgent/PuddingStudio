# 工作区智能体 Hub

| 入口 | 用途 |
|---|---|
| [常驻收件箱](HubInboxCoordinator.cs) | 按工作区和接收者持久化，先提交再唤醒，支持按关联 ID 续等和确认游标。 |
| [HubGateway](HubGateway.cs) | 调度方打开回合并持有租约。租约只能收紧发信上限，保留去重记录和已用额度。内存网关在同一临界区完成授权、额度检查、去重、投递及事件记录。 |
| [Hub 契约](../PuddingAgentHub.Contracts/IHubTurnEndpoint.cs) | 消息端点只访问回合绑定的身份、同伴和收件箱。 |
| [施工队管理](../PuddingRuntime/Services/AgentTools/ManageAgentsTool.cs) | 常驻主会话显式获得 `cap-manage-agents` 后可独立挂载 `manage_agents`。管理开关同时增删任务与施工队能力。内置工具与 CLI 每次调用均按[当前清单](../PuddingCore/Tasks/IAgentManagementGrantChecker.cs)独立校验对应能力，任务队员不可转授。 |
| [主对话任务管理](../PuddingRuntime/Services/TaskTools/ManageTasksTool.cs) | 仅开启工作区任务且清单显式授权 `cap-manage-tasks` 的用户主对话可获 `ManageTasks`。与内置工具共用执行器，工作区和操作人取自回合身份。 |
| [同伴回合](../PuddingHost/Services/StudioChatHubTurn.cs) | `task_get` 仅在本人有效指派、已登记协作的非终态卡、首选本人且未指派的 Ready 卡内解析至少 8 位的唯一十六进制前缀。绑定任务时仅限该卡，绑定指派时必须匹配本人当前指派。 |
| [协作登记](../PuddingPlatform/Services/Tasks/TaskDiscussionService.cs) | 管理者用 `manage_tasks` 的 `grant_peer_access` / `revoke_peer_access` 和完整 `task_id`、`agent_id` 授予或撤销查卡、留言权限。按工作区、卡、同伴取最近一次登记。可同时登记工作树绝对路径和分支，不授予认领或验收权限。 |
| [同伴留言](../PuddingPlatform/Services/Tasks/TaskDiscussionService.cs) | `task_comment` 使用完整 ID，事务内复核有效指派或协作登记。已登记协作者可用 `deliverable` 标记交付。单条最多 16000 字符，每轮跨卡合计最多新增 5 条，同卡同 `operationId` 重试不重复计数。 |
| [任务讨论邀请](../PuddingHost/Services/StudioChatHubTurn.cs) | 受邀 CLI 只能用 `manage_tasks` 读取当前任务的讨论、回复邀请原留言。每次读写复核邀请，显式回复和自动回帖共用同一个回复 ID。 |
| [命令适配器](../PuddingHubShim/HubCommandAdapter.cs) | 根据驱动探测结果选择通道，解析严格 JSON 命令。 |
| [回合管道](../PuddingHubShim/HubTurnPipe.cs) | 以当前 Windows 用户和回合工作进程为边界的本机请求入口，取消时关闭连接。 |
| [设计与施工清单](../../Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md) | 线程生命周期、驱动挂载和后续投递调度。 |
