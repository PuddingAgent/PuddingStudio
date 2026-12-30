---
title: 2026-12-08 独立 Workflow 全屏页面与 Jev 等 15 项基础组件落地
author: hyfree
date: 2026-12-08
last_reviewed: 2026-12-08
status: archived
description: "将任务看板与 Workflow 编排升级为独立全屏页面（/workflows 与 /workspace/:id/workflows），扩展 15 项基础 Workflow 组件（接入 IJevDecisionService 的分类器/打分器/判断器、计数器、Python/C# 编译执行、HTTP Web 请求、条件分支、延迟等待、数据模板变换等）并完成全屏紧凑布局与编排器可折叠三栏重构（前端 v6.25.0）。"
categories: [docs, changelog]
tags: [workflow, pipeline, jev, standalone-page, ui, v6.25.0]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-08-Workflow-First组件契约与全量UI重构.md]
related_files: [Source/PuddingPipelineDsl/PipelineDslModels.cs, Source/PuddingCore/Pipelines/TaskPipelineContracts.cs, Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs, Source/PuddingPlatform/Services/Pipelines/TaskPipelineSchemaBootstrapper.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs, Source/PuddingPlatformTests/Services/TaskPipelineServiceTests.cs, Source/PuddingPlatformAdmin/src/pages/workflows/index.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx, Source/PuddingPlatformAdmin/src/components/pipeline/WorkflowStudioView.tsx, Source/PuddingPlatformAdmin/src/services/platform/pipelineTypes.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.tsx, Source/PuddingPlatformAdmin/config/routes.ts]
slug: changelog-2026-12-08-standalone-workflow-page-and-jev-components
draft: false
---

# 2026-12-08 独立 Workflow 全屏页面与 Jev 等 15 项基础组件落地

## 变更内容

### 1. 独立全屏 Workflow 工作台与入口
- 新增独立全屏页面 [`Source/PuddingPlatformAdmin/src/pages/workflows/index.tsx`](../../../../Source/PuddingPlatformAdmin/src/pages/workflows/index.tsx)（`100vw × 100vh`，懒加载 `@/pages/workspace-tasks` 以严格满足 Chat 首屏 bundle 门禁），支持 `/workflows?workspace=<id>` 与 `/workspace/:id/workflows` 路由。
- 在 [`Source/PuddingPlatformAdmin/config/routes.ts`](../../../../Source/PuddingPlatformAdmin/config/routes.ts) 注册 `layout: false` 独立路由及侧边菜单入口 `Workflow 工作台`，并在 [`Source/PuddingPlatformAdmin/src/locales/zh-CN/menu.ts`](../../../../Source/PuddingPlatformAdmin/src/locales/zh-CN/menu.ts) 补齐中文菜单名。
- [`Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.tsx`](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.tsx) 顶部「Workflow 工作台」按钮改为直接跳转 `/workflows?workspace=<id>` 并移除旧弹窗加载代码；页内顶栏集成「← 返回对话」与工作空间下拉切换器。

### 2. 15 项基础 Workflow 组件（含 Jev 算子接入）
- **DSL 契约扩展**：[`Source/PuddingPipelineDsl/PipelineDslModels.cs`](../../../../Source/PuddingPipelineDsl/PipelineDslModels.cs) 扩展 `PipelineNodeKinds`（新增 `classifier`、`scorer`、`judge`、`codeExec`、`httpRequest`、`counter`、`condition`、`delay`、`transform`），为 `PipelineNodeSpec` 新增 `Config` 字段与 `FlexibleStringDictionaryConverter`（支持 YAML/JSON 未加引号的数字/布尔值自动转换）。
- **复用既有 Jev 服务**：[`Source/PuddingCore/Pipelines/TaskPipelineContracts.cs`](../../../../Source/PuddingCore/Pipelines/TaskPipelineContracts.cs) 与 [`Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs`](../../../../Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs) 注入既有 `IJevDecisionService`，实现 `EvaluateOperatorNodeAsync`：
  - `classifier` → `JevQuestionType.Choice`（多选分类器）
  - `scorer` → `JevQuestionType.Score`（量化打分器 + `passThreshold`）
  - `judge` → `JevQuestionType.Noul`（真假/通过判断器 + `trueThreshold`）
- **引擎确定性组件执行**：
  - [`Source/PuddingPlatform/Services/Pipelines/TaskPipelineSchemaBootstrapper.cs`](../../../../Source/PuddingPlatform.Persistence/Services/Pipelines/TaskPipelineSchemaBootstrapper.cs) 新增幂等持久化表 `pipeline_run_counters`。
  - [`Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs`](../../../../Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs) 实现 `classifier` / `scorer` / `judge`、`counter`（累加/重置/阈值分流）、`condition`（`contains | notContains | equals | regex | gte | lte`）、`codeExec`（Python 脚本或 C# .NET 10 隔离编译执行）、`httpRequest`（模板化 Web 请求）、`delay`（延迟调度）与 `transform`（上下文模板拼装），失败或未通过阈值时优先路由至 `rejected` 边。

### 3. 全屏 UI 布局与可视化编排器优化（前端 `v6.25.0`）
- [`Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx`](../../../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx)：合并顶部冗余层级为单行紧凑顶栏（返回对话 + 工作区切换 + `运行与任务流 | Workflow 编排器 | 事件与 Hook` + 指标 + 动作按钮），切入编排器或事件中心时自动隐藏任务筛选栏，最大化画布可用面积。
- [`Source/PuddingPlatformAdmin/src/components/pipeline/WorkflowStudioView.tsx`](../../../../Source/PuddingPlatformAdmin/src/components/pipeline/WorkflowStudioView.tsx)：15 类基础组件按 4 大分组（智能体与人工 / 判定与评估 Jev / 代码与外部集成 / 流程控制与事件）展示并支持即时搜索；工具栏单行化并支持左右侧栏一键折叠（`leftOpen` / `rightOpen`）；右侧检查器补齐所有新增组件的结构化配置表单。
- 同步更新代码地图：[`Source/PuddingPlatformAdmin/src/pages/code_map.md`](../../../../Source/PuddingPlatformAdmin/src/pages/code_map.md)、[`Source/PuddingPlatformAdmin/src/pages/workspace-tasks/code_map.md`](../../../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/code_map.md)，前端版本递增至 `6.25.0`。

## 验证状态

- 后端集成单测：`dotnet test Source\PuddingPlatformTests\PuddingPlatformTests.csproj --filter "FullyQualifiedName~TaskPipelineServiceTests" --no-restore --nologo` → **3/3 通过**（含 `EndToEnd_JevOperators_Counter_Condition_Transform_WorkCleanly` 6 节点端到端测试）。
- 后端 DSL 单测：`dotnet run --project Source\PuddingPipelineDslTests\PuddingPipelineDslTests.csproj --no-restore` → **6/6 通过**。
- 后端宿主编译：`dotnet build Source\PuddingHost\PuddingHost.csproj --no-restore --nologo` → **0 错误**。
- 前端静态与单测：`tsc --noEmit` 0 错误；Jest `workspace-tasks/` + `ChatMain.test.tsx` → **12 suites / 101 tests 全部通过**。
- 前端生产构建与体积门禁：`max build` 成功生成 `workflows/index.html`；`check-chat-bundle-budget.cjs` → **OK**（`sync=1391929 chat=416766 common=455366`，零泄漏）。
- 部署验收：见下方桌面端部署验证结果（构建完成并上线后由进程外探针核验）。

## 未完成 / 后续可选演进

- 高级编排组件（`ForEach/Map` 并行扇出、`SubWorkflow` 子工作流嵌套、`Notify` 多渠道通知、`WaitEvent` 运行中等待外部回调事件）已列入评估路线，按需在后续迭代落地。
