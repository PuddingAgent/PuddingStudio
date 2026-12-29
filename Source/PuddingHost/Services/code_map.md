# PuddingHost / Services 代码地图

> 上级索引：[PuddingHost](../code_map.md) · 定位：连接器宿主与消息入口、钉钉/飞书/Slack 接入、心跳后台服务、热重载与宿主诊断。

| 路径 | 用途 |
|------|------|
| [ConnectorHost.cs](ConnectorHost.cs) · [MessageGatewayIngress.cs](MessageGatewayIngress.cs) · [ConnectorDeliveryDispatcher.cs](ConnectorDeliveryDispatcher.cs) | 连接器统一管理、入站消息受理与出站投递分发 |
| [飞书连接器](FeishuConnectorFactory.cs) · [流式回复](FeishuStreamingProjectionWorker.cs) · [语音发送](FeishuTtsDeliveryService.cs) · [图片准备](FeishuImageUploadPreparationService.cs) | 飞书连接器工厂、流式回复投影与音视频和图片发送 |
| [DingTalkConversationIngress.cs](DingTalkConversationIngress.cs) · [DingTalkGroupChannel.cs](DingTalkGroupChannel.cs) · [DingTalkPublicAgent.cs](DingTalkPublicAgent.cs) · [DingTalkTurnExecutor.cs](DingTalkTurnExecutor.cs) | 钉钉企业群公开问答接入与回执日志 |
| [SlackConnectorFactory.cs](SlackConnectorFactory.cs) | Slack 连接器工厂与凭据接线 |
| [HeartbeatService.cs](HeartbeatService.cs) · [ReviewWorkerHostedService.cs](ReviewWorkerHostedService.cs) | Agent 心跳唤醒与评审 Worker 后台服务。主会话运行受限时按原间隔延期，不投递心跳。只读摘要超时即省略 |
| [ConfigHotReloadService.cs](ConfigHotReloadService.cs) · [JsonConfigSeedService.cs](JsonConfigSeedService.cs) · [AgentManifestCatalog.cs](AgentManifestCatalog.cs) | 配置文件热重载、默认配置播种与 Agent 清单目录 |
| [KeyVaultStartupValidationService.cs](KeyVaultStartupValidationService.cs) · [GatewayAuthService.cs](GatewayAuthService.cs) | 启动期密钥校验与网关鉴权 |
| [PlatformEventDispatchHostedService.cs](PlatformEventDispatchHostedService.cs) | 按提交信号和定时轮询驱动插件投递与流水线触发，两个循环分别退避 |
| [HostActivePluginSubscriptionSource.cs](HostActivePluginSubscriptionSource.cs) · [HostWorkspacePluginEventTarget.cs](HostWorkspacePluginEventTarget.cs) | 宿主侧活跃插件事件订阅与投递目标 |
| [StudioCliRuntime.cs](StudioCliRuntime.cs) | 主聊和委派按配置解析项目目录，未配置时各用私有目录。隔离租约与会话状态保留在 RuntimeRoot。 |
| [内置任务队员](BuiltInCrewTools.cs) | 按回合补齐单卡执行工具。通用终端关闭，独立验收员不获执行工具。CLI 工作树回收另建作用域。 |
| [StudioWorkflowBridge.cs](StudioWorkflowBridge.cs) | 工作流 CLI 节点按命令复核开工资格。编码使用隔离工作树，规划与核验使用临时目录，均不续接聊天或开放私聊工具 |
| [StudioChatHubTurn.cs](StudioChatHubTurn.cs) | 常驻主聊和未绑定任务的内部委派可管理看板，[邮箱](StudioCliPeerMailbox.cs)逐次复核工作区写权限与智能体状态。 |
| [同伴观测与插话](StudioChatHubTurn.Peers.cs) · [API 工具](StudioPeerTools.cs) | API 和 CLI 共用回合名册复核、主会话定位、查询冷却与双向发信限额。 |
| [系统 CLI 探测](SystemCliDiscovery.cs) | 复用本机扫描和模型探测进程，独立于工作区个人安装授权 |
| [阶段 CLI](StudioStageCli.cs) · [阶段 API](StudioStageApiExecutor.cs) | [可用性](StudioStageModelHealth.cs)检查额度和熔断。CLI 复核安装，API 在独立 AgentLoop 会话按阶段限制工具 |
| [委派与受邀讨论](StudioChatHubTurn.cs) | 委派轮通过 task_claim 绑定本人已获指派的卡。受邀讨论仅挂载当前任务的 `manage_tasks`，不读取主聊历史或私信。 |
| [同伴列表与发信预算](StudioChatHubTurn.cs) | 内部协作可发现同账号的常驻同伴，委派历史私信限原联系人。仅获智能体管理授权的主聊可查看施工队和 `detail=fleet`。 |
| [同伴等待登记](StudioChatHubTurn.cs) | `hub_set_wait` 限本轮有权查看的同伴，`hub_list_peers` 只读返回等待关系和轮询提示，回合关闭即清理。 |
| [协作工具](StudioChatHubTurn.Coordination.cs) · [内置公告工具](StudioAnnouncementTools.cs) | 有权限的常驻智能体共享工作区公告，CLI 主聊天可订阅同伴空闲与公告更新。 |
| [订阅续接](StudioHubEventWorker.cs) | 复核发起回合、账号、绑定、主会话及同伴状态，以固定请求编号提交一次性通知。 |
| [派单回合交付](StudioChatHubTurn.cs) | `task_get` / `task_claim` / `task_comment`。`manage_tasks` 仅限本卡 `comment`。 |
| [派单命令边界](TaskAssignmentCommands.cs) · [权限与审计](StudioCliRuntime.cs) | 每次按当前指派和工作树检查命令，再按智能体访问档位调用统一审批。主机启动时的全局授权不替代派单授权。 |
| [派单回合验收](StudioChatHubTurn.cs) | `task_submit_verification` 绑定当前指派、期望版本与本执行者在本卡发出的交付留言 |
| [派单只读诊断](TaskAssignmentDiagnostics.cs) | `task_read_diagnostics` 复核指派与租约，限本账号本工作区的当前会话或未关联会话记录，返回脱敏、限长的诊断摘要。 |
| [StudioCliPeerMailbox.cs](StudioCliPeerMailbox.cs) | 核实委派来源、联系人与转发链。成功私信回信按原请求唯一入队，续跑只补原请求摘录且不自动回传。普通来信只补同一来源的上轮答复摘录。 |
| [StudioCliInboxRouteResolver.cs](StudioCliInboxRouteResolver.cs) | 核验发信账号、任务邀请和系统派单。施工队进入绑定任务会话，常驻 CLI 智能体须匹配发件箱原文、有效指派、投递绑定和安装账号。 |
| [IndexPrebuildService.cs](IndexPrebuildService.cs) · [CodeIndexStatusProbe.cs](CodeIndexStatusProbe.cs) · [FullTextIndexStatusProbe.cs](FullTextIndexStatusProbe.cs) | 代码/全文索引预构建与状态探针。全文预建和状态共用显式配置的 `FullTextIndex.Scopes` |
| [SqlStatementMetricsReportService.cs](SqlStatementMetricsReportService.cs) · [AgentDailySummaryHostedService.cs](AgentDailySummaryHostedService.cs) | 数据库 SQL 统计定时上报与每日摘要后台任务 |
