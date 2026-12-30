# 工作区智能体 Hub

[回合授权与配额](HubGateway.cs)和[同伴活动](HubPeerActivity.cs)只在内存中维护状态。文件写入由[持久层](../PuddingAgentHub.Persistence/code_map.md)负责。

| 入口 | 用途 |
|---|---|
| [常驻收件箱](../PuddingAgentHub.Persistence/HubInboxCoordinator.cs) | 按工作区和接收者持久化，先提交再唤醒，支持按关联 ID 续等和确认游标。 |
| [CLI 插话收件箱](../PuddingAgentHub.Persistence/HubSteeringInbox.cs) | 按工作区、账号和接收者隔离。主会话复核来源后领取，工具返回或简报续接成功后确认。 |
| [HubGateway](HubGateway.cs) | 调度方打开回合并持有租约。租约只能收紧发信上限，保留去重记录和已用额度。内存网关在同一临界区完成授权、额度检查、去重、投递及事件记录。 |
| [同伴等待状态](HubPeerActivity.cs) | 按工作区、账号与智能体隔离本轮等待关系。循环检测只沿已登记的关系进行，重复查询提示不改变忙闲或派单权限。 |
| [工作区公告](../PuddingAgentHub.Persistence/HubAnnouncementBoard.cs) | 工作区内共享有序短公告，按发布者与操作编号去重。 |
| [一次性订阅](../PuddingAgentHub.Persistence/HubEventSubscriptions.cs) | 同伴空闲和公告更新的订阅持久化，按身份撤销，用固定操作编号续接原会话。 |
| [Hub 契约](../PuddingAgentHub.Contracts/IHubTurnEndpoint.cs) | 消息端点只访问回合绑定的身份、同伴和收件箱。 |
| [智能体管理](../PuddingRuntime/Services/AgentTools/ManageAgentsTool.cs) · [权限复核](../PuddingCore/Tasks/IAgentManagementGrantChecker.cs) | 管理开关只控制常驻主会话新建、配置和回收其他智能体。 |
| [任务管理](../PuddingRuntime/Services/TaskTools/ManageTasksTool.cs) | 启用工具的常驻智能体在可写工作区的主聊和未绑定任务的内部委派中可用 `manage_tasks`。`accept` 签收需当前验收凭据。 |
| [同伴回合](../PuddingPlatform/Services/Studio/StudioChatHubTurn.cs) · [展示编号](../PuddingCore/Tasks/TaskDisplayKey.cs) | `task_get`、`task_claim` 和看板管理支持展示编号，长数字编号需加 `#`。按任务绑定和可见范围解析，操作时复核权限。 |
| [任务编号解析](../PuddingPlatform.Persistence/Services/Tasks/TaskDisplayLookup.cs) | 查卡时 8～31 位十六进制前缀限本人指派、登记协作或首选本人的 Ready 卡。 |
| [协作登记](../PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs) · [会话简报](../PuddingCliRuntime/CliSessionBrief.cs) | 登记仅开放查卡和留言。以 `task_get` 的 `accessMode` 和 `allowedActions` 为准。正式派单用 `assign` |
| [同伴留言](../PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs) | `task_comment` 按完整卡号和操作编号去重。单卡 `comment` 共用指派或登记检查和额度，每条 16000 字符，每轮 5 条。 |
| [任务讨论邀请](../PuddingPlatform/Services/Studio/StudioChatHubTurn.cs) | 受邀 CLI 只能用 `manage_tasks` 读取当前任务的讨论、回复邀请原留言。每次读写复核邀请，显式回复和自动回帖共用同一个回复 ID。 |
| [命令适配器](../PuddingHubShim/HubCommandAdapter.cs) | 根据驱动探测结果选择通道，解析严格 JSON 命令。 |
| [回合管道](../PuddingHubShim/HubTurnPipe.cs) | 以当前 Windows 用户和回合工作进程为边界的本机请求入口，取消时关闭连接。 |
| [设计与施工清单](../../Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md) | 线程生命周期、驱动挂载和后续投递调度。 |
