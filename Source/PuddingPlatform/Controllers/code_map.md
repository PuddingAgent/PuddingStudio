# PuddingPlatform / Controllers 代码地图

> 上级索引：[PuddingPlatform](../code_map.md) · 定位：管理端 Web API、外部集成 API v1 与基础页面/会话控制器。

## 目录结构

| 目录 | 职责 | 典型入口 |
|------|------|----------|
| [Api/](Api/) | 管理端 JSON / SSE / WebSocket API（按业务域划分，见下表） | `ConversationOpenApiController` · `TaskController` · `VoiceController` |
| [External/V1/](External/V1/) | External API v1（`pdt_v1_` opaque Token、ETag、幂等与 `202 + Location`） | [ExternalTaskController.cs](External/V1/ExternalTaskController.cs) · [ExternalWorkspaceAgentController.cs](External/V1/ExternalWorkspaceAgentController.cs) · [ExternalAgentAdaptersController.cs](External/V1/ExternalAgentAdaptersController.cs) · [ExternalApiGateFilter.cs](External/V1/ExternalApiGateFilter.cs) |

## `Api/` 主要域路由速查

| 业务域 | 关键控制器（均位于 `Api/` 下） |
|--------|-------------------------------|
| 对话、Turn 与事件流 | [ConversationOpenApiController.cs](Api/ConversationOpenApiController.cs) · [ConversationTurnsController.cs](Api/ConversationTurnsController.cs) · [SessionEventsController.cs](Api/SessionEventsController.cs) · [AgentChatApiController.cs](Api/AgentChatApiController.cs) · [MessageSearchController.cs](Api/MessageSearchController.cs) |
| 工作区与 Agent 管理 | [WorkspaceApiController.cs](Api/WorkspaceApiController.cs) · [WorkspaceAgentApiController.cs](Api/WorkspaceAgentApiController.cs) · [AgentConfigurationApiController.cs](Api/AgentConfigurationApiController.cs) · [AgentWorkApiController.cs](Api/AgentWorkApiController.cs) · [AgentDirectoryController.cs](Api/AgentDirectoryController.cs) |
| Task、Goal 与编排 | [TaskController.cs](Api/TaskController.cs) · [TaskSchedulingController.cs](Api/TaskSchedulingController.cs) · [TaskPipelineApiController.cs](Api/TaskPipelineApiController.cs) · [GoalCommandsController.cs](Api/GoalCommandsController.cs) · [GoalQueriesController.cs](Api/GoalQueriesController.cs) · [ExecutionReviewController.cs](Api/ExecutionReviewController.cs) · [AgentOrchestrationApiController.cs](Api/AgentOrchestrationApiController.cs) |
| 工具、审批与技能 | [ToolCatalogApiController.cs](Api/ToolCatalogApiController.cs) · [ToolApprovalAdminApiController.cs](Api/ToolApprovalAdminApiController.cs) · [SkillHubController.cs](Api/SkillHubController.cs) · [WorkspaceSkillApiController.cs](Api/WorkspaceSkillApiController.cs) |
| LLM、语音与视觉 | [LlmProviderApiController.cs](Api/LlmProviderApiController.cs) · [LlmModelApiController.cs](Api/LlmModelApiController.cs) · [VoiceController.cs](Api/VoiceController.cs) · [RealtimeVoiceController.cs](Api/RealtimeVoiceController.cs) · [VisionArtifactApiController.cs](Api/VisionArtifactApiController.cs) |
| 安全、密钥与外部接入 | [AuthApiController.cs](Api/AuthApiController.cs) · [KeyVaultController.cs](Api/KeyVaultController.cs) · [AdminAccessTokenController.cs](Api/AdminAccessTokenController.cs) · [AdminAgentAdaptersController.cs](Api/AdminAgentAdaptersController.cs) · [ChannelDevelopmentTrustController.cs](Api/ChannelDevelopmentTrustController.cs) |
| 统计、记忆与诊断 | [StatsApiController.cs](Api/StatsApiController.cs) · [UsageSummaryController.cs](Api/UsageSummaryController.cs) · [MemoryLibraryAdminController.cs](Api/MemoryLibraryAdminController.cs) · [DiagnosticsTimelineController.cs](Api/DiagnosticsTimelineController.cs) · [RuntimeDiagnosticsController.cs](Api/RuntimeDiagnosticsController.cs) |
