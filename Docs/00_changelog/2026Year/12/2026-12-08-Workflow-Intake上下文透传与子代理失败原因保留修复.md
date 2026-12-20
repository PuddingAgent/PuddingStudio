---
title: 2026-12-08 Workflow Intake 上下文透传与子代理失败原因保留修复
author: hyfree
date: 2026-12-08
last_reviewed: 2026-12-08
status: archived
description: "修复经典研发流水线 `collect-issue` 丢弃初始需求写出空 `{}` 导致 `fix-code` 阻塞、Runtime 吞掉 `status=FAILED` 的 `meta.reason` 退化为 `Execution ended with state=Failed`、以及流水线失败时丢弃子代理完整回复的问题（前端 v6.26.1）。"
categories: [docs, changelog]
tags: [workflow, pipeline, intake, bugfix, subagent, v6.26.1]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-08-Workflow显式模型路由与子代理执行修复.md]
related_files: [Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs, Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs, Source/PuddingPlatformTests/Services/TaskPipelineServiceTests.cs, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskPipelineView.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowLaunchDrawer.tsx, Source/PuddingPlatformAdmin/package.json]
slug: changelog-2026-12-08-workflow-intake-context-and-failure-reason-fix
draft: false
---

# 2026-12-08 Workflow Intake 上下文透传与子代理失败原因保留修复

## 根因定位

针对 `测试3`（`prun_e591e2a2c87a46cb858`）中 `fix-code` 节点报 `NeedHuman（agent_execution_failed）` 且界面仅显示 `Execution ended with state=Failed` 的现象，排查日志与会话归档确认存在三条叠加缺陷：

1. **初始输入与 Intake 断链**：前端 `TaskPipelineView` 发起流水线仅传 `initialPrompt` 未传 `inputPayloadJson`，后端 `StartRunAsync` 仅将 `InitialPrompt` 写入首节点消息，而 `builtin.task.intake`（`collect-issue`）只读 `run.InputPayloadJson` 导致写出 2 字节空 `{}` 且交接摘要无任务内容，下游 `fix-code` 看不到用户需求。
2. **Runtime 丢失 `FAILED` 原因**：`AgentExecutionService.Buffered.cs` 处理 `CompletionVerdict.Failed`（及 `MaxToolCallsTotal`/`MaxRounds`）时未给 `executionError` 赋值，导致 `finalErrorMessage` 退化为无信息量的 `Execution ended with state=Failed`。
3. **Platform 丢弃子代理诊断回复 & 误注入 `report_task_result`**：`SqliteTaskPipelineService` 在 `!turnResult.Succeeded` 时丢弃 `turnResult.Reply`；`RuntimeTaskPipelineNodeAgentRunner` 传入 `TaskPlanId` 触发 `TaskPlannerContextBuilder` 注入并不存在的 `report_task_result` 约束。

## 变更内容

- [`AgentExecutionService.Buffered.cs`](../../../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs)：在 `CompletionVerdict.Failed` 分支将 `loopResp.Meta?.Reason`（回退截断版 `finalMessage`）写入 `executionError`，并补齐 `MaxToolCallsTotal` / `MaxRounds` 分支的 `executionError`。
- [`RuntimeTaskPipelineNodeAgentRunner.cs`](../../../../Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs)：节点与 Checker 子代理不再误传 `TaskPlanId`（避免注入 `report_task_result` 约束），并在会话上下文中明确节点交付约定。
- [`SqliteTaskPipelineService.cs`](../../../../Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs)：
  - `StartRunAsync` 自动将 `InitialPrompt` 合并/合成为可读 UTF-8 JSON 存入 `input_payload_json`；
  - `builtin.task.intake` 汇总 `run.InputPayloadJson`、`Title`、`TaskId` 与入口节点用户消息，以非转义 UTF-8 JSON 写入 `intake.json` 并在交接摘要中透传需求内容；
  - `BuildNodeExecutionPrompt` 补充 `DirectoryWeakIsolation` 环境说明及旧运行的入口消息兜底；`EnsureNodeLeaseAsync` 支持从 `inputPayloadJson`/`metadata` 的 `repositoryPath`/`repoPath`/`projectRoot` 解析显式仓库目录；
  - 子代理失败时同时保留真实 `Error` 与完整 `Reply` 到节点消息与 `NeedHuman` 提示中。
- [`TaskPipelineView.tsx`](../../../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskPipelineView.tsx)、[`WorkflowLaunchDrawer.tsx`](../../../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowLaunchDrawer.tsx)、[`package.json`](../../../../Source/PuddingPlatformAdmin/package.json)（`6.26.0` → `6.26.1`）：发起流水线弹窗与发起抽屉均将标题/描述/验收标准/初始指令写入 `inputPayloadJson`，并在打开发起弹窗时自动回显首个模板的默认模型路由。
- [`TaskPipelineServiceTests.cs`](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/TaskPipelineServiceTests.cs)：新增回归用例 `IssueToCommit_CollectIssuePropagatesInitialPromptAndSubAgentFailurePreservesReply`。

## 验证状态

- `dotnet build Source\PuddingRuntime\PuddingRuntime.csproj --no-restore --nologo` → 0 错误。
- `dotnet test Source\PuddingPlatformTests\PuddingPlatformTests.csproj --filter "FullyQualifiedName~TaskPipelineServiceTests" --no-restore --nologo` → **4/4 通过**（exit code 0）。
- 前端（`v6.26.1`）：`pnpm exec tsc --noEmit` 0 错误；`pnpm exec jest src/pages/workspace-tasks/ --runInBand` → **11 suites / 79 tests 通过**；`pnpm run build` 与 `check-chat-bundle-budget.cjs` 通过（`sync=1391929 chat=416766 common=455366`）。
- 未完成部分：尚未重新发布/重启当前运行中的 Desktop/Core 进程（需待重建部署生效后复测）。
