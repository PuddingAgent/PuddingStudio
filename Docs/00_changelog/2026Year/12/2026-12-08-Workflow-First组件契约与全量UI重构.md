---
title: Workflow-First 组件契约、多终态路由与统一工作台 UI 推倒重构（R1-R4）
author: hyfree
date: 2026-12-08
last_reviewed: 2026-12-08
status: archived
description: "按「SubAgent 默认执行 + 主代理管理 Workflow（并可作为 agent.main 路由节点）」范式完成 R1-R4 推倒重构：升级 IR v3.1 支持 YAML/JSON 双向转换、组件生命周期 Hook 与自定义事件、多终态（completed/rejected/failed/needHuman）后处理路由、SSE 实时流，并重构前端为「运行与任务流 | React Flow 多出口 Workflow 编排器 | 事件与 Hook 中心」+ 新发起抽屉（v6.24.0）。"
categories: [docs, changelog]
tags: [workflow-first, components, hooks, events, yaml, react-flow, sse, ui-ux]
related_docs: [Docs/11_design/任务流水线统一工作台UI-UX与交互流程规划-2026-12-08.md, Docs/07_architecture/114ADR-100任务流水线与统一工作流编排架构ADR.md]
related_files: [Source/PuddingPipelineDsl/PipelineDslModels.cs, Source/PuddingPipelineDsl/PipelineYamlConverter.cs, Source/PuddingPipelineDsl/DeclarativeJsPipelineCompiler.cs, Source/PuddingPipelineDsl/PipelineGraphBuilder.cs, Source/PuddingCore/Pipelines/TaskPipelineContracts.cs, Source/PuddingPlatform/Services/Pipelines/TaskPipelineSchemaBootstrapper.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs, Source/PuddingPlatform.Api/Controllers/Api/TaskPipelineApiController.cs, Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowLaunchDrawer.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowStudioView.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowEventsHubView.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskPipelineView.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/PipelineNodeMonitorDrawer.tsx]
slug: changelog-2026-12-08-workflow-first-refactor-r1-r4
draft: false
---

# 2026-12-08：Workflow-First 组件契约、多终态路由与统一工作台 UI 推倒重构（R1–R4）

## 变更摘要

按照 [Workflow-First 统一工作台规划](../../../11_design/任务流水线统一工作台UI-UX与交互流程规划-2026-12-08.md)，完成后端内核升级与前端整体交互逻辑推倒重建：

### R1：组件契约 IR v3.1、YAML/JSON 互转与多终态路由内核
- **`PuddingPipelineDsl`**：
  - 升级 `PipelineDslModels.cs` 至 IR `v3.1`，新增组件类型 `subAgent / mainAgent / checker / tool / humanGate / eventEmit / hook`、组件级 `Hooks`（生命周期事件 + 发射自定义事件）、边级多终态出口 `Outcome`（`completed / rejected / failed / needHuman / deferred / custom` + `MaxRetries` + `HandoffTemplate`）及画布坐标字段。
  - 新增零依赖 `PipelineYamlConverter.cs`，支持 YAML ⇄ JSON 双向转换；升级 `DeclarativeJsPipelineCompiler.cs` 自动识别 YAML/JSON/JS，前向边保持严格 DAG 环检同时允许有限回退边（如 `code-review --[rejected]--> fix-code`）。
  - 升级 `PipelineBuiltinTemplates`：`CreateIssueToCommitTemplate` 增加 `rejected` 打回修复边与 `failed` 路由至 `main-agent-triage` 主代理接管节点；新增 `CreateMainAgentDirectTemplate` 单步直达主代理模板。
- **平台控制面与 Runtime**：
  - `TaskPipelineSchemaBootstrapper.cs` 幂等新增 `pipeline_custom_events`、`pipeline_custom_hooks` 表及 `pipeline_trigger_deliveries` 审计列。
  - `SqliteTaskPipelineService.cs` 实现组件 Hook 生命周期触发与自定义事件发射、`rejected` / `failed` 多终态后处理路由、`humanGate` / `eventEmit` / `mainAgent` 执行、`EscalateNodeToMainAgentAsync` 人工一键交主代理接管，以及自定义事件/Hook/触发器完整 CRUD。
  - `TaskPipelineApiController.cs` 新增 `POST dsl/convert`、`GET runs/{runId}/stream`（SSE 实时推送）、`POST .../escalate-main-agent`、`POST templates/main-agent-direct`、`DELETE definitions/{graphId}`、`DELETE triggers/{triggerId}`、`GET events/deliveries` 与自定义事件/Hook 全部接口。

### R2–R4：前端推倒重构（`Source/PuddingPlatformAdmin` v6.23.0 → v6.24.0）
- **顶层工作台重构（`index.tsx`）**：切换为 Workflow-First 三大工作区 **`运行与任务流` | `Workflow 编排器` | `事件与 Hook`**，右上角主按钮升级为 **`发起任务 / Workflow`**。
- **全新发起抽屉（`WorkflowLaunchDrawer.tsx`）**：取代旧单 Agent 新建逻辑，支持卡片式选择多阶段子代理 Workflow 模板（带内联链路与多终态预览）或显式选择「路由给主代理（单步直达处理）」。
- **React Flow 多出口可视化编排器（`WorkflowStudioView.tsx`）**：基于内置 `@xyflow/react` 实现模板库、6 类组件面板、右侧四色语义出口端口（绿完成 / 橙打回 / 黄人工 / 红失败）拖拽拉线、右侧四 Tab 属性检查器（执行体 / 门禁 / Hook 与事件 / Handoff）、以及顶栏 **`可视化画布 ⇄ YAML 契约 ⇄ JSON 契约`** 三态同步与版本保存。
- **事件与 Hook 中心（`WorkflowEventsHubView.tsx`）**：上游事件源全景、触发规则路由表 CRUD、自定义事件与可复用 Hook 库、实时投递审计流与模拟重放演练台。
- **实时 SSE 监控与主代理接管（`TaskPipelineView.tsx` / `PipelineNodeMonitorDrawer.tsx`）**：接入 `subscribePipelineRunStream` 实时推送、顶部「待我处理」收件箱聚合提示条、节点多终态流向标签与一键「交主代理接管」。

## 验证状态

- `dotnet run --project Source\PuddingPipelineDslTests\PuddingPipelineDslTests.csproj --no-restore`：6/6 通过。
- `dotnet test Source\PuddingPlatformTests\PuddingPlatformTests.csproj --filter "FullyQualifiedName~TaskPipelineServiceTests" --no-restore --nologo`：2/2 端到端测试通过（含 YAML 多终态 `rejected` 回退、Hook 发射自定义事件与 `failed` 路由至 `mainAgent` 接管闭环）。
- `dotnet build Source\PuddingHost\PuddingHost.csproj --no-restore --nologo`：0 错误。
- 前端校验（`v6.24.0`）：
  - `tsc --noEmit`：0 错误。
  - Jest（`workspace-tasks/` + `ChatMain.test.tsx`）：12/12 套件、102/102 用例通过。
  - `max build` + `check-chat-bundle-budget.cjs`：通过（`sync=1391428 chat=417808 common=455366`）。
- 线上热部署：经 Guardian 热更新 Core + `v6.24.0` 前端静态产物并实机验证（见本次验收回执）。
