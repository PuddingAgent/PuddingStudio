---
title: Workflow 执行服务与 Studio 基线
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: archived
description: "单独纳入工作流运行和编排接入所需的既有实现，验证旧引擎的四条集成链路。"
categories: [docs, changelog]
tags: [workflow, pipeline, studio]
related_docs: [Docs/12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md]
related_files: [Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs, Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/WorkflowStudioView.tsx]
slug: changelog-workflow-host-studio-baseline-2026-12-11
draft: false
---

# Workflow 执行服务与 Studio 基线

为 [M2 接入](../../../12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md) 单独收录 SQLite 服务、工作线程、Runtime 执行器、宿主装配、隔离与策略依赖和 Studio 编排组件。保留工作树中的前端基线版本 6.27.0。原算子链测试补上端口名，同时保留旧引擎读取的 outcome。

独立产物中通过 MTP 执行 TaskPipelineServiceTests，4 项通过，0 项跳过。VSTest 在启动测试宿主时因无法访问父进程中止。端口路由和目录消费由后续提交接入。

提交门禁另执行 438 项 MSTest（含上述 4 项），全部通过。宿主 xUnit 项目按推导过滤器未匹配，整项目回退时 VSTest 在父进程监视处被 Windows 拒绝，未执行断言。沿用本次工作已获准的 VSTest 环境例外提交。
