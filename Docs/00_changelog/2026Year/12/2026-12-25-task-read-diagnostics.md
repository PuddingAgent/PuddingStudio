---
title: 2026-12-25 派单回合只读诊断
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "系统派单回合可查询本工作区的脱敏运行记录和传输失败，查询不写入任务或会话日志。"
categories: [docs, changelog]
tags: [studio, puddinghub, diagnostics]
related_docs: [Source/PuddingHost/Services/code_map.md, Tools/StudioCliAgents/code_map.md]
related_files: [Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs, Source/PuddingPlatform/Services/Studio/TaskAssignmentDiagnostics.cs, Source/PuddingCliRuntime/CliSessionBrief.cs, Tools/StudioCliAgents/pudding-hub.mjs, Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/StudioCliInboxTests.cs, Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/TaskAssignmentDiagnosticsTests.cs]
slug: changelog-2026-12-25-task-read-diagnostics
draft: false
---

# 2026-12-25 派单回合只读诊断

系统派单回合可查询本工作区的脱敏运行记录和传输失败，查询不写入任务或会话日志。关联 WaveB-1 任务 `97ae7280092449c39cefc09be462c39c`。

## 改动

- `Tools/StudioCliAgents/pudding-hub.mjs` 仅在 `--task-assignment` 挂载 `task_read_diagnostics`，`Source/PuddingCliRuntime/CliSessionBrief.cs` 同步派单提示。检索失败会明确提示重试。
- `Source/PuddingHost/Services/StudioChatHubTurn.cs` 连接 [只读查询](../../../../Source/PuddingPlatform/Services/Studio/TaskAssignmentDiagnostics.cs)。先复核回合账号与指派，读前及返回前检查持久租约和指派绑定。按工作区筛选 `runtime_activity`，排除其他用户和其他会话。仅投影诊断字段，按错误码目录或状态生成说明，文本字段经 `DiagnosticEvidenceRedactor.Sanitize` 处理。默认最近一小时，最长 24 小时，最多 100 条，整个结果的 UTF-8 JSON 不超过 16 KiB。
- 更新 [Host 服务地图](../../../../Source/PuddingHost/Services/code_map.md) 和 [CLI 地图](../../../../Tools/StudioCliAgents/code_map.md)。在 `Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/` 下更新 `StudioCliInboxTests.cs` 并新增 `TaskAssignmentDiagnosticsTests.cs`。

## 验证

- 集成工程及 Host 构建通过。SDK 11 全依赖 Rebuild 触发 [已知传递引用问题](2026-12-20-test-consolidation-g3.md)，仅在临时构建参数中对 `PuddingPipelineRouting` 禁用传递项目引用，复原变异后 Rebuild 0 错误。
- `dotnet test` 对 StudioCliInbox、StudioChatHubIntegration、StudioPeerHub、TaskAssignmentDiagnostics 四组集成测试执行 106 项，全部通过，含原有派单 48 项和新增诊断 5 项。CLI 会话、Hub 管道和诊断组件定向测试 77 项全部通过。
- 两次独立变异分别移除标识符脱敏和 SQL 工作区条件，分别因测试密钥原文和错误截断标记失败。恢复后复绿。SQLite 开启 `query_only` 后查询成功，模拟存储不可用时异常向上传递。

## 验证边界

使用隔离数据库、本地 ACP 测试驱动和真实 MCP 管道验证。未部署到运行中的产品，未读取实际用户日志。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
