# PuddingPlatform.Api / Controllers 代码地图

> 上级索引：[PuddingPlatform.Api](../code_map.md) · 定位：管理端 Web API、外部集成 API v1 与基础页面/会话控制器。

## 目录结构

| 目录 | 职责 | 典型入口 |
|------|------|----------|
| [Api/](Api/) | 管理端 JSON / SSE / WebSocket API（按业务域划分，见下表） | `ConversationOpenApiController` · `TaskController` · `VoiceController` |
| [External/V1/](External/V1/) | v1（`pdt_v1_` opaque Token、ETag、幂等与 `202 + Location`） | [任务](External/V1/ExternalTaskController.cs) · [工作区 Agent](External/V1/ExternalWorkspaceAgentController.cs) · [适配器](External/V1/ExternalAgentAdaptersController.cs) · [准入](External/V1/ExternalApiGateFilter.cs) |

- [工作区访问守卫](Api/WorkspaceRouteAuthorizationFilter.cs) 在宿主全局注册，统一校验工作区参数与[资源归属](Api/WorkspaceResourceOwner.cs)。[访问策略](../../PuddingPlatform.Persistence/Services/WorkspaceAccessQuery.cs) 优先采用显式成员权限，只有所在团队的成员继承团队权限，系统管理员主动开启全公司共享后才允许公司级继承，管理操作用 `RequireWorkspaceAccess` 声明门槛。[职能角色](../../PuddingPlatform.Persistence/Services/WorkspaceRoles.cs)限定写权限，提报和复测等使用 `RequireWorkspaceCapability` 单独授权。
- [常驻智能体主线](Api/SessionApiController.cs) 按工作区和智能体共享，已有主线可只读打开，创建和发送需要写权限。[任务会话](../../PuddingPlatform/Services/AgentChat/ScopedChatSessionService.cs) 还须匹配任务授权与会话所有者。
- [工作区访问守卫](Api/WorkspaceRouteAuthorizationFilter.cs) 在宿主全局注册，统一校验工作区参数与[资源归属](Api/WorkspaceResourceOwner.cs)。[访问策略](../../PuddingPlatform.Persistence/Services/WorkspaceAccessQuery.cs) 优先采用显式成员权限，只有所在团队的成员继承团队权限，系统管理员主动开启全公司共享后才允许公司级继承，管理操作用 `RequireWorkspaceAccess` 声明门槛。
- [常驻智能体主线](Api/SessionApiController.cs) 按工作区和智能体共享，已有主线可只读打开，创建和发送需要写权限。[任务会话](../../PuddingPlatform/Services/AgentChat/ScopedChatSessionService.cs) 还须匹配任务授权与会话所有者。

## `Api/` 主要域路由速查

| 业务域 | 关键控制器（均位于 `Api/` 下） |
|--------|-------------------------------|
| 移动端 | [设备配对与扫码登录](Api/MobileAuthController.cs)（配对后需由账号本人在 Web 单独启用每台手机） · [待办、租约与实时推送](Api/AttentionController.cs) · [审批决策](Api/ApprovalController.cs) |
| 制成品与版本 | [工作区上传、下载、发布与限时分享](Api/WorkspaceArtifactsController.cs) · [流式表单](Api/ArtifactMultipart.cs) |
| 智能体提问 | [问题列表、详情与作答](Api/AgentUserQuestionsController.cs) 共用当前用户和工作区权限校验 |
| 对话、Turn 与事件流 | [ConversationOpen](Api/ConversationOpenApiController.cs) · [ConversationTurns](Api/ConversationTurnsController.cs) · [SessionEvents](Api/SessionEventsController.cs)（全局流指标仅限管理员，压缩原文须校验源会话和后续会话归属） · [AgentChat](Api/AgentChatApiController.cs) · [MessageSearch](Api/MessageSearchController.cs) |
| 本机 MCP 绑定 | [ExternalAgentBindingsController](Api/ExternalAgentBindingsController.cs) 按工作区和管理账号隔离，只在创建和重置时返回一次性凭据 |
| 本机 MCP 监听 IP 和端口 | [LocalMcpServerSettingsController](Api/LocalMcpServerSettingsController.cs) 工作区管理者可读，仅系统管理员可修改 |
| 工作区与 Agent 管理 | [Workspace](Api/WorkspaceApiController.cs)（成员候选限工作区所属团队，平台管理员可跨团队查询） · [WorkspaceAgent](Api/WorkspaceAgentApiController.cs) · [AgentConfiguration](Api/AgentConfigurationApiController.cs) · [AgentWork](Api/AgentWorkApiController.cs) · [AgentDirectory](Api/AgentDirectoryController.cs) |
| 智能体通讯录分组 | [AgentFolders](Api/AgentFoldersController.cs) 按工作区读写目录及常驻智能体归属。只允许删除空目录，移动不得指向自身或后代 |
| 工作区 Git | [WorkspaceGitApiController.cs](Api/WorkspaceGitApiController.cs) · [WorkspaceGitWorktreesApiController.cs](Api/WorkspaceGitWorktreesApiController.cs) 提供仓库能力、差异摘要与单文件 Diff、暂存/提交、分支与远程管理，以及三源工作树全景、新建、预演回收与安全移除。见[交付快照](../../../Docs/07_architecture/工作区Git只读接口.md)与[增强方案](../../../Docs/12_features/2026-12-29-Git控制台增强方案.md) |
| 工作区 GitHub | [WorkspaceGitHubApiController.cs](Api/WorkspaceGitHubApiController.cs) 提供[目标来源、交付检查和仓库搜索](../../../Docs/07_architecture/工作区GitHub与提交搜索.md)，以及 `gh` 登录态探测、Issue/PR 列表与详情、受控创建 Issue/Draft PR/评论（写前密钥拦截、频控与幂等）和 Issue/PR↔任务双向关联 |
| 工作区文件 | [WorkspaceFileApiController.cs](Api/WorkspaceFileApiController.cs) 经 [WorkspaceEvidenceAccessAttribute.cs](Api/WorkspaceEvidenceAccessAttribute.cs) 检查读权限。`files/tree` 和 `files/lines` 枚举目录、按版本引用行段，`files/content` 和 `files/preview` 读取文档及交付物。预览加 `extended=true` 可读媒体信息和 ZIP 目录。通过 `files/download-ticket` 获取短效票据，`files/download` 支持原件下载、受限内联和 Range，[files/archive](Api/WorkspaceFileApiController.Archive.cs) 打包目录 |
| 任务管理 | [任务入口](Api/TaskController.cs) · [查询](Api/TaskController.Queries.cs) · [编辑](Api/TaskController.Edits.cs) · [分诊与复测](Api/TaskController.Triage.cs) · [证据清单与签署](Api/TaskController.Evidence.cs) · [批量更新](Api/TaskController.Batch.cs) · [状态命令](Api/TaskController.Commands.cs) · [两级关联](Api/TaskController.Hierarchy.cs) |
| 任务执行 | [依赖图与改边](Api/TaskController.Dag.cs) · [详情投影](Api/TaskController.Projection.cs) · [增量续传](Api/TaskController.Watch.cs) · [建单并启动](Api/TaskController.Launch.cs) · [智能体占用与派单冲突](Api/TaskController.Resources.cs) |
| 调度与流水线 | [六阶段项目室与调度策略](Api/TaskStageController.cs) · [TaskSchedulingController.cs](Api/TaskSchedulingController.cs) · [定时计划](Api/WorkspaceSchedulesController.cs) · [TaskPipelineApiController.cs](Api/TaskPipelineApiController.cs) |
| Goal、评审与编排 | [GoalCommandsController.cs](Api/GoalCommandsController.cs) · [GoalQueriesController.cs](Api/GoalQueriesController.cs) · [ExecutionReviewController.cs](Api/ExecutionReviewController.cs) · [AgentOrchestrationApiController.cs](Api/AgentOrchestrationApiController.cs) |
| 工具、审批与技能 | [ToolCatalogApiController.cs](Api/ToolCatalogApiController.cs) · [ToolApprovalAdminApiController.cs](Api/ToolApprovalAdminApiController.cs) · [SkillHubController.cs](Api/SkillHubController.cs) · [WorkspaceSkillApiController.cs](Api/WorkspaceSkillApiController.cs) |
| [统一模型目录与模型池](Api/ModelPoolControllers.cs) | 系统管理员维护本机工具与全局池，工作区写成员管理本区覆盖，普通成员可查询脱敏目录 |
| LLM、语音与视觉 | [LlmProvider](Api/LlmProviderApiController.cs) · [LlmModel](Api/LlmModelApiController.cs) · [CliQuota](Api/CliQuotaApiController.cs) · [Voice](Api/VoiceController.cs) · [RealtimeVoice](Api/RealtimeVoiceController.cs) · [VisionArtifact](Api/VisionArtifactApiController.cs) |
| 登录来源校验 | [密码](Api/AuthApiController.cs) · [两步验证](Api/AuthApiController.Mfa.cs) · [通行密钥](Api/AuthApiController.Passkeys.cs) 共用限流，仅从右向左采信[显式配置的代理](../../../Docs/13_runbooks/Nginx-CDN-安全反代与内外API隔离配置.md)转发的地址 |
| 密钥与外部接入 | [KeyVault](Api/KeyVaultController.cs) · [AdminAccessToken](Api/AdminAccessTokenController.cs) · [AdminAgentAdapters](Api/AdminAgentAdaptersController.cs) · [ChannelDevelopmentTrust](Api/ChannelDevelopmentTrustController.cs) |
| 统计、记忆与诊断 | [Stats](Api/StatsApiController.cs) · [UsageSummary](Api/UsageSummaryController.cs) · [MemoryLibraryAdmin](Api/MemoryLibraryAdminController.cs) · [DiagnosticsTimeline](Api/DiagnosticsTimelineController.cs) · [RuntimeDiagnostics](Api/RuntimeDiagnosticsController.cs) · [遥测与工具审计](Api/TelemetryMetricsController.cs) |
