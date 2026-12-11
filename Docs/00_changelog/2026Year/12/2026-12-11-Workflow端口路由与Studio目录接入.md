---
title: Workflow 端口路由与 Studio 目录接入
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: archived
description: "按节点执行轮次保存输出、裁决边与交接，以同一份 DSL 目录驱动 Runtime 算子和 Studio 连线。"
categories: [docs, changelog]
tags: [workflow, pipeline, studio, sqlite]
related_docs: [Docs/12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md, Docs/00_changelog/2026Year/12/2026-12-11-Workflow执行服务与Studio基线.md]
related_files: [Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineRouting.cs, Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs, Source/PuddingPlatform/Controllers/Api/TaskPipelineApiController.cs, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowStudioView.tsx, Source/PuddingPlatformTests/Services/TaskPipelinePortRoutingTests.cs]
slug: changelog-workflow-m2-port-routing-studio-2026-12-11
draft: false
---

# Workflow 端口路由与 Studio 目录接入

承接[执行服务与 Studio 基线](2026-12-11-Workflow执行服务与Studio基线.md)，完成[施工规划](../../../12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md)的 M2 宿主接入。

- SQLite 在同一事务内保存节点输出、边裁决和下游状态。汇合等待所有前向入边都有结果，未选路径递归剪枝，回环按边限次。历史节点可缺省结构化输出。进程重启后，已开始、结果未知的节点等待人工确认。
- Runtime、端口目录与 Studio 共用 judge、scorer 和 classifier 的配置语义。目录 GET 返回组件、默认端口、动态规则和可引用字段，批量解析 POST 返回各节点实际出口。运行时按选中路径解释模板，发布成功出口前使用 Core 支持的 JSON Schema 关键字校验结构化结果。
- 前端版本升至 6.28.0。提交中的工作区入口直接打开 Studio。混合工作树保留已有综合工作台，用户可从工作台进入编排。
- MTP 定向通过 19 项平台集成、2 项 Runtime、16 项路由和 67 项 DSL 测试。集成用例使用文件 SQLite、在线备份、受控 Jev 和真实 HTTP 请求，覆盖菱形汇合、同源多口、回环耗尽、并发领取、恢复、目录及非法连线。前端 3 项 Jest 用例、TypeScript 检查、生产构建和聊天首屏体积门禁通过。独立检出构建 Core 成功。

M3 的节点级实时推送和 M4 的统一运行画布仍待施工。
