# PuddingPlatform / Services 代码地图

> 上级索引：[PuddingPlatform](../code_map.md) · 定位：平台核心业务服务、事件与读模型投影、消息路由与自主调度引擎。

## Studio 与宿主管理

- [任务图片](Tasks/TaskImages.cs) 按工作目录校验上传，按卡片正文、验收标准、最近留言排序并限定总量。补读只认当前任务可见的工作区图片引用。
- [项目上下文](Tasks/ProjectContextHub.cs) 从当前工作区绑定文档和前置交付组装派单内容，首次发送固定快照。
- [任务预算](Tasks/TaskCostGuard.cs) 按账本检查任务、UTC 日与工作区额度，[阶段路由](Tasks/StageModelRouter.cs) 在获准模型池内按环节选择。
- [CLI 与同伴协作](Studio/code_map.md) 负责对话、任务桥和投递核验。
- [节点权限](NodeWorkspaceAccess.cs) 与 [子代理池管理](SubAgentPoolAdministration.cs) 为管理 API 提供作用域内的查询与更新。
- [消息投影](MessageGateway/FeishuStreamingProjectionWorker.cs) 消费已提交事件。[存储维护](../../PuddingPlatform.Maintenance/Services/StorageManagement/StorageMaintenanceService.cs) 经协调器执行已预览的清理。
- [索引状态](../../PuddingPlatform.Maintenance/Services/Indexing/FullTextIndexStatusProbe.cs) 只读已装配的索引供给。

## 核心领域子目录

| 目录 | 职责 | 关键入口 / 约束 |
|------|------|-----------------|
| [ReleaseCenter/](ReleaseCenter/) | 制成品、版本与外链 | [目录服务](ReleaseCenter/ArtifactCatalog.cs) · [归档任务文件](ReleaseCenter/TaskArtifactPublisher.cs) 与 [API](../../PuddingPlatform.Api/Controllers/Api/WorkspaceArtifactsController.cs) 共用流式存储 |
| [Mobile/](Mobile/) | 设备签名、扫码登录、个人待办与审批租约 | [建表](../../PuddingPlatform.Persistence/Services/Mobile/MobileSchema.cs) · [验签](Mobile/DeviceProof.cs) · [清理过期二维码](Mobile/MobileQrLoginCleanup.cs) · [审批](Mobile/ApprovalGrants.cs) · [推送与兜底](Mobile/AttentionWorker.cs) |
| [AgentChat/](AgentChat/) | 执行前预算/身份冻结、首屏读模型映射与有界查询 | `ExecutionRunCoordinator` 按本轮身份汇报 [CLI 进度](AgentChat/CliExecutionProgress.cs) · `ConversationOpenQueryService` · `AgentConversationProjectionService` · `AgentMainSessionResolver` |
| [智能体提问](AgentUserQuestionService.cs) | API 与 CLI 共用问题单、用户收件箱与作答 | [回合受理](../../PuddingPlatform.Persistence/Services/ConversationAcceptanceStore.cs) 在同一事务写入回答、用户消息和执行命令 |
| [智能体目录](WorkspaceAgentFileService.Folders.cs) | 工作区目录树和常驻智能体归属 | 目录关系保存在平台库，未分组的智能体没有归属记录 |
| [Conversation/](Conversation/) | 对话受理处理器（提交 Turn、系统命令、手动压缩、Steering、被动通知） | `SubmitTurnHandler` · `RequestCompactionHandler` · `CreateSteeringHandler` · `ConversationNotificationStore` |
| [外部 Hub](MessageFabric/LocalHubBackend.cs) · [任务与记忆](MessageFabric/LocalHubActions.cs) | 账号作用域内的协作 | [回复投影](MessageGateway/ConversationReplyProjectionWorker.cs) 核对原投递后写入持久收件箱 |
| [常驻管理](Agents/TaskCrewAgentService.Residents.cs) | 按工作区和调用者去重，创建和重放绑定主会话。[局部更新](WorkspaceAgentFileService.Management.cs)与[归档](WorkspaceAgentFileService.Directory.cs) | [列表](WorkspaceAgentRosterProvider.cs)与[房间](MessageFabric/WorkspaceRoomParticipantResolver.cs)共用投递判据。写锁内核对常驻身份、本人限制、CLI 归属和归档版本 |
| [MCP 智能体管理](MessageFabric/LocalHubAgentActions.cs) · [局部更新](WorkspaceAgentFileService.Management.cs) | 按绑定和工作区复核权限、去重写入 | 任务队员沿用施工队回收流程，已回收的清单只读 |
| [命令领取](../../PuddingPlatform.Persistence/Services/Execution/SqliteExecutionLeaseStore.cs) · [执行协调](AgentChat/ExecutionRunCoordinator.cs) | 领取事务分配尝试序号，首次领取授予内置会话一次恢复机会 | 沿用原租约、取消监视与唯一终态 |
| [评审路由](Reviews/ReviewModelRouter.cs) | 单次评审在绑定前可按首字延迟选择备选模型 | 价格版本与预算按实际选定的模型冻结 |
| [MessageFabric/](MessageFabric/) | 跨 Agent 消息路由、固化与未认领队列投影 | `MessageRouter` · `MessageFabricStore`（`inform/report_result` 只通知，仅 `ask/request_review/delegate` 执行） |
| [MessageGateway/](MessageGateway/) | 渠道 Connector 回信投影（含飞书图片/语音与失败诊断） | `ConversationReplyProjectionWorker`（只从 committed terminal event 投影） |
| [Goals/](Goals/) · [Reviews/](Reviews/) | [派发与受理](../../PuddingPlatform.Persistence/Services/Goals/GoalIterationAdmission.cs)各自重验续行资格，[结算](../../PuddingPlatform.Persistence/Services/Goals/GoalSettlementStore.cs)按无进展阈值决定是否重排 | `GoalReviewCompletionGate` · `ReviewJobStore` · `ReviewCompletionProjection` |
| [舰队状态](Agents/FleetStatusReader.cs) | 汇总常驻智能体、任务队员和在办卡。调用时复核管理权限，按 UTC 日统计用量 | 与派发器共用积压计数，与 [Chat Worker](AgentChat/ChatExecutionWorker.cs) 共用宿主并发上限 |
| [阶段](Tasks/TaskStageService.cs) · [流转](Tasks/TaskStageService.Transitions.cs) | [自主调度](Tasks/StageAutonomousSchedulerWorker.cs)按[任务图](Tasks/TaskDagReader.cs)、优先级和关键路径派发，复核依赖与写权限 | [隔离执行](Tasks/StageExecution.cs)使用平台租约。实施缺范围时回退，证据、独立验收和用户确认通过后串行归档 |
| [阶段选模](Tasks/StageModelRouter.cs) · [队员与通道](Tasks/StageExecutor.cs) | 在派发事务内复核池、提供方、模型、成员容量并预留智能体 | [API 工具](Tasks/StageApiTools.cs)限制操作与写入范围。仅干净工作树上的基础设施故障允许同池切换 |
| [七步证据清单](../../PuddingPlatform.Persistence/Services/Tasks/TaskEvidence.cs) · [验收签署](Tasks/TaskCommandService.Evidence.cs) | 立项锁定业务标准，规划冻结测试清单。交付版本变化后须重新自测和独立签署，合并凭据核对工作区主干 | 返回缺失步骤，保留自由验收项 |
| [分诊](Tasks/TaskCommandService.Triage.cs) · [准入](../../PuddingPlatform.Persistence/Services/Tasks/TaskTriage.cs) | 追问和复测打回通过任务收件箱与订阅通知本人 | 只有已立项的非 Issue 单据可进入派发、认领和自动执行 |
| [单据直启](Tasks/TaskLaunchService.cs) · [派发](Tasks/TaskDispatcher.cs) · [队员回收](Agents/TaskCrewReclaimer.cs) | 建单、验收清单、专属负责人及任务会话 | 指派与发件箱同事务。[阶段结算](../../PuddingPlatform.Persistence/Services/Tasks/StageStorage.cs)与预留释放同事务登记临时队员，提交后按原运行回收。其他队员按结案状态回收 |
| [负责人唤醒](Eventing/TaskOwnerWakeupWorker.cs) · [任务订阅](../../PuddingPlatform.Persistence/Services/Eventing/AgentSubscriptionStore.cs) | 仅合并同工作区直接子卡的关键事件 | 复核指派及任务会话或常驻领队主线，单据游标与回合受理同事务 |
| [施工队](Agents/TaskCrewAgentService.cs) · [清单](WorkspaceAgentFileService.Crew.cs) · [租约](Agents/TaskCrewWorktrees.cs) | 按卡批建、停稳后软回收、历史保留。仅按平台签发的收据释放独立工作树。 | [派发准入](../../PuddingPlatform.Persistence/Services/Tasks/TaskDispatchAdmission.cs)按工作区积压和写入范围缓派 |
| [Scheduling/](Scheduling/) · [Tasks/](Tasks/) | [事件调度](Scheduling/TaskSchedulingCoordinator.cs)按验收回执唤醒后继。[启动事务](../../PuddingPlatform.Persistence/Services/Goals/TaskGoalDispatchTransactionStore.cs)区分工作流、常驻 CLI 和 Goal | [定时扫描](Scheduling/WorkspaceAutomationScheduleWorker.cs)与[投递](Scheduling/WorkspaceScheduleService.cs) |
| [任务执行摘要](Tasks/TaskExecutionView.cs) · [并发查询](Tasks/TaskResourceReader.cs) | 按绑定、开工与活性派生展示分区 | 按常驻名录筛选实际占用，与待派卡声明比对 |
| [列表](Tasks/TaskCatalogReader.cs) · [待确认](Tasks/TaskInboxReader.cs) · [续跑](Pipelines/PipelineInbox.cs) | [写事务](../../PuddingPlatform.Persistence/Services/Tasks/SqliteWorkspaceTaskStore.cs)去重后按工作区或父卡分配递增编号。UUID 为主键，编号不回收。共用[排序和游标](../../PuddingPlatform.Persistence/Services/Tasks/TaskListOrder.cs) | 按卡计数，在写事务内复核用户、版本、步骤轮次和提问时间 |
| [单卡交付](Tasks/TaskDeliveryReader.cs) · [验收与关闭校验](../../PuddingPlatform.Persistence/Services/Tasks/TaskConclusionGate.cs) | 按版本读取独立签字和逐项引用，已签收交付按结案事件追溯。增删行数来自已签字的变更。原始差异、路径和用例名限管理员 | 写事务内核对证据和执行记录 |
| [验收受理](../../PuddingPlatform.Persistence/Services/Tasks/TaskGateStore.cs) · [单卡验收](Tasks/TaskGateWorker.cs) · [结算](Tasks/TaskGateSettlement.cs) | 按交付版本去重。普通交付走[独立签署](Tasks/TaskGateWorker.Evidence.cs)，配置的自动检查须匹配唯一[宿主策略](../../PuddingTaskPolicy/Tasks/TaskGatePolicy.cs)，持有效租约逐项记录机检和评审结果 | 中间事件沿用排队事件的因果链，结算事件与完成或返修同事务 |
| [交付预检](Tasks/TaskStageCheckConsumer.cs) · [编排](Tasks/TaskStageCheckRunner.cs) | 默认关闭，按交付留言去重，[本机编测](Tasks/TaskStageCheckProcess.cs)与[只读评审](Tasks/TaskStageCheckReview.cs)汇总回帖 | [协作登记](../../PuddingPlatform.Persistence/Services/Tasks/TaskStageCheckBinding.cs)只能选用宿主按卡允许的工作树，预检无权签署或结案 |
| [存储约束](../../PuddingPlatform.Persistence/Services/Tasks/TaskGateSchema.cs) · [指派](Tasks/TaskCommandService.cs) · [撤回与停止](Tasks/TaskCommandService.Stop.cs) | 直接指派时建立认领绑定。手动改状态不能替代认领或释放 | 撤回限未认领直派。无匹配规则且验收从未启动时，显式关闭可在核实本轮成功退出及无其他占用后释放指派，不签发验收凭据 |
| [交付回执](../../PuddingPlatform.Persistence/Services/Tasks/TaskStageCheckReceipt.cs) · [证据核验](../../PuddingPlatform.Persistence/Services/Tasks/TaskStageCheckRecovery.cs) | [执行修复](Scheduling/TaskExecutionRepairCoordinator.cs)核对本轮交付帖和可信 Git 提交 | 仅补录证据并排队，仍经正式验收 |
| [交付提交](Tasks/TaskAgentCommandService.cs) | 执行者侧 claim 与看板派单回合的受限提交验收：校验指派出处与交付留言归属 | 复用 `ApplyDispositionAsync(completed)` 的验收门禁，不绕过门禁 |
| [Execution/](Execution/) · [ExecutionBudgets/](ExecutionBudgets/) | 执行控制与预算编排 | [SQLite 执行日志](../../PuddingPlatform.Persistence/Services/Execution/SqliteExecutionJournal.cs) · [预算账本](../../PuddingPlatform.Persistence/Services/ExecutionBudgets/ExecutionBudgetStore.cs) |
| [AgentWork/](AgentWork/) · [Agents/](Agents/) · [AgentPool/](../../PuddingPlatform.Persistence/Services/AgentPool/) | 单轮 Work 公共 API 后端、Agent 目录与池管理 | `CanonicalAgentWorkBackend` · `AgentWorkTargetResolver` |
| [StorageManagement/](../../PuddingPlatform.Maintenance/Services/StorageManagement/) | Core 存储治理、保留策略与在线维护协调 | `PlatformStorageReclaimPolicy`（与 `PuddingHost/Storage` 协同） |
| [事件](Eventing/) | [交付帖](../../PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs)、任务和门禁与[领域事件](../../PuddingPlatform.Persistence/Services/Eventing/DomainEventOutboxWriter.cs)同事务写入 | [流水线消费](Eventing/PipelineTriggerOutboxConsumer.cs)使用独立游标，按工作区和事件编号去重 |
| [编排](../../PuddingPlatform.Orchestration/Services/Orchestration/) · [Plugins/](Plugins/) · [Mcp/](Mcp/) | 多 Agent 编排、插件委托租约与 MCP 平台服务 | `PluginAgentApiLeaseFactory` |
| [Pipelines/](Pipelines/code_map.md) | 任务流水线定义、启动、运行、节点调度与验收 | 看板、工具与调度请求共用运行控制，交付时核对任务范围与验收凭据 |
| [Security/](Security/) · [ExternalApi/](ExternalApi/) · [Diagnostics/](Diagnostics/) | 外部 Access Token（`pdt_v1_`）、External API 支撑与平台诊断 | — |
| [统一目录](Models/UnifiedModelCatalog.cs) · [本机工具](Models/CliProviderService.cs) | [全局池](../../PuddingPlatform.Persistence/Services/Models/GlobalModelPoolService.cs)与[工作区覆盖](../../PuddingPlatform.Persistence/Services/Models/WorkspaceModelPoolStore.cs) | `IModelPoolResolver` 按池标识合并，删除工作区记录恢复继承 |
| [配置](Configuration/) · [模型](Models/) · [文件](Files/) · [快照](Snapshot/) · [规划](../../PuddingPlatform.Persistence/Services/TaskPlanning/) · [待办](../../PuddingPlatform.Persistence/Services/Todo/) | 配置存储、模型策略、文件、快照与待办辅助服务 | `AgentExecutionSnapshotFactory` |

## 关键根级服务文件

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [SessionStateManager.cs](../../PuddingPlatform.Persistence/Services/SessionStateManager.cs) · [SessionEventStreamService.cs](SessionEventStreamService.cs) | 会话状态扇出与 SSE 事件流有界追赶 | 配合 [SnapshotRequiredCheck.cs](SnapshotRequiredCheck.cs)（`cursor + 1 < minAvailableSequence`） |
| [ConversationEventStore.cs](../../PuddingPlatform.Persistence/Services/ConversationEventStore.cs) · [ConversationProjector.cs](ConversationProjector.cs) · [ConversationProjectionWorker.cs](ConversationProjectionWorker.cs) | 对话事件持久存储与投影 Worker | 同步维护 checkpoint 与首屏读模型 |
| [SessionSteeringService.cs](../../PuddingPlatform.Persistence/Services/SessionSteeringService.cs) | API 回合的插话队列 | 按目标回合消费，用户优先于父代理和同伴 |
| [AgentPeekService](../../PuddingPlatform.Persistence/Services/AgentChat/AgentPeekService.cs) | 汇总获准查看的单次运行 | 读模型和近期事件只返回有界预览与工具元数据 |
| [ChatHistoryService.cs](../../PuddingPlatform.Persistence/Services/ChatHistoryService.cs) · [ChatMessageRepository.cs](../../PuddingPlatform.Persistence/Services/ChatMessageRepository.cs) · [RawSessionLogService.cs](../../PuddingPlatform.Maintenance/Services/RawSessionLogService.cs) | 聊天历史读写、增量扫描与原始转录/Lucene 检索 | 支持 `ContentPartsJson` 多模态信封 |
| [WorkspaceProjectRootResolver.cs](../../PuddingPlatform.Persistence/Services/WorkspaceProjectRootResolver.cs) · [WorkspaceProjectRootCache.cs](../../PuddingPlatform.Persistence/Services/WorkspaceProjectRootCache.cs) | 解析工作区项目根，供 PTC 相对目录校验与流水线默认仓库使用 | 运行参数和定义中的显式仓库优先，`.pudding-pipelines` 始终留在托管工作区 |
| [DocumentPreviewPathPolicy.cs](DocumentPreviewPathPolicy.cs) · [WorkspacePathValidator.cs](WorkspacePathValidator.cs) | 工作区文档预览只读校验，拒绝目录联接和文件链接 | 仅未设置 `ProjectBasePath` 时使用 `PUDDING_DOCS_ROOT` 或仓库标记，项目目录失效或缺文件时不跨根查找 |
| [读取](WorkspaceGitReader.cs) · [写入](WorkspaceGitWriter.cs) · [工作树](WorkspaceGitWorktreeService.cs) | 校验权限、物理路径与冻结交付。按仓库串行写入并审计，提供工作树清单及回收预演 | 工作树须匹配租约、分支与 Git 登记。占用时拒绝写入。增删与 `Tools/Dev/worktree.py` 共用 `.git/pudding-lifecycle.lock` |
| [WorkspaceRepositorySearch](WorkspaceRepositorySearch.cs) · [TaskGitHubIssues](Tasks/TaskGitHubIssues.cs) | 本地提交与 GitHub 条目搜索、Issue/PR↔任务双向关联 | 任务关联按当前工作区、项目根和仓库隔离 |
| [WorkspaceFileBrowserFactory.cs](WorkspaceFileBrowserFactory.cs) | [文件浏览](../../PuddingWorkspace.Contracts/WorkspaceFileBrowsing.cs)按授权绑定项目根或托管根 | 仅访问本工作区当前根，拒绝重解析点，校验打开的文件句柄及版本 |
| [DeliverablePathResolver.cs](DeliverablePathResolver.cs) · [工作树校验](DeliverablePreview.Worktrees.cs) · [预览](DeliverablePreview.cs) | 预览、下载和[目录打包](Tasks/TaskDeliverableArchiveService.cs)共用根目录授权及文件句柄校验，文件树引用锁定当前根 | 相对路径优先项目根，仅默认工作区未配置项目时发现宿主仓库。绝对路径仅限本工作区、项目及 Git 双向登记的工作树。逐段拒绝重解析点，读取前复核文件句柄 |
| [实例](WorkspaceAgentFileService.cs) · [模板](AgentTemplateFileService.cs) | 显式管理授权共用写锁和 `WithManagementGrant`，普通编辑保留现有授权 | 分片含 `.Configuration.cs` / `.Directory.cs` / `.ModelPolicy.cs`。`CreateAgentAsync` 可用 `WebChatTrustMode` 原子写入 `web-chat` 信任（缺省受限），并在写锁内自动确保常驻 `MainSessionId`（失败回滚） |
| [SubAgentManager.cs](../../PuddingPlatform.SubAgents/Services/SubAgentManager.cs) · [SubAgentPool.cs](../../PuddingPlatform.SubAgents/Services/SubAgentPool.cs) | 子代理生命周期、归档与池管理 | — |
| [KeyVaultService.cs](KeyVaultService.cs) · [JWT 签发](../../PuddingPlatform.Api/Services/JwtTokenFactory.cs) · [ChannelDevelopmentTrust.cs](ChannelDevelopmentTrust.cs) | 密钥库、JWT 签发与渠道开发信任策略 | 未落盘文件默认 `restricted`；新建向导显式选择的 `web-chat` 信任由 `CreateAgentAsync` 经 `SaveAsync` 原子落盘，外部渠道保持受限 |
| [AudioTranscription](AudioTranscriptionService.cs) · [RealtimeAudioTranscriptionService.cs](RealtimeAudioTranscriptionService.cs) · [VoiceSynthesisService.cs](VoiceSynthesisService.cs) · [VisionArtifactStorageService.cs](VisionArtifactStorageService.cs) | 统一语音 ASR/TTS 与视觉 Artifact 存储 | — |
| [TokenUsageRecorder.cs](../../PuddingPlatform.Persistence/Services/TokenUsageRecorder.cs) · [LlmGatewayUsageRecorder.cs](../../PuddingPlatform.Persistence/Services/LlmGatewayUsageRecorder.cs) · [TokenCostService.cs](../../PuddingPlatform.Persistence/Services/TokenCostService.cs) | 网关用量落库、日聚合与费用核算 | — |
