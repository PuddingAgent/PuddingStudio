---
title: 2026-12-26 PuddingStudio 任务自动派发与验收接力
author: hyfree
date: 2026-12-26
last_reviewed: 2026-12-26
status: archived
description: "主聊可为已授权的任务启用自动派发，验收回执触发后续调度，CLI 认领后可交付送验。"
categories: [docs, changelog]
tags: [studio, scheduling, tasks, cli]
related_docs: []
related_files: [Source/PuddingRuntime/Services/TaskTools/ManageTasksTool.cs, Source/PuddingPlatform/Services/Scheduling/TaskSchedulingCoordinator.cs, Source/PuddingPlatform/Services/Goals/TaskGoalDispatchTransactionStore.cs, Source/PuddingPlatform/Services/Tasks/TaskInboxReader.cs, Tools/StudioCliAgents/pudding-hub.mjs]
slug: changelog-2026-12-26-studio-auto-dispatch-handoff
draft: false
---

# 2026-12-26 PuddingStudio 任务自动派发与验收接力

## 现场与范围

本次只读核对 default 工作区 494 张卡。40 张未结束卡全部停在 Backlog，均未启用自动派发，执行时段均为继承。一次调度扫描中有 8 名空闲智能体，入选任务为 0。原主聊管理工具没有暴露自动派发开关，私聊登记也不会形成正式派单。

按下表顺序归类，每张卡只计一次。统计反映核对时的看板状态。

| 优先核对项 | 卡数 | 处理方式 |
|---|---:|---|
| 已有子卡 | 5 | 母卡只汇总进度 |
| 缺少描述或验收标准 | 5 | 补齐工作范围和通过条件 |
| 类型仍为 general | 13 | 先核实是否仍需执行，再确定调研、实施、测试等类型 |
| 类型为 security | 2 | 当前没有此类执行计划，保留手动审核 |
| 前置任务未通过 | 5 | 等待当前版本的正式验收回执 |
| 其余 | 10 | 包含已有合并记录和指定人工操作的卡，先核对交付和执行授权 |

## 改动

- `Source/PuddingRuntime/Services/TaskTools/ManageTasksTool.cs`、`Tools/StudioCliAgents/pudding-hub.mjs` 与 `Source/PuddingHost/Services/StudioChatHubTurn.cs` 对齐管理参数和工作区校验。新建默认手动，更新开关要求卡号和最新版本。授权后按叶子任务填写 `auto_dispatch_enabled=true`、描述、验收标准、类型和 `depends_on_task_ids`。执行时段和合并权限仍受原策略约束。
- `Source/PuddingPlatform/Services/Tasks/WorkspaceTaskAdminService.cs` 在父子关系、依赖和清单写入后才发布派发资格。分步更新失败时保持关闭。
- `Source/PuddingPlatform/Services/Scheduling/TaskSchedulingCoordinator.cs` 与 `TaskEventLedgerTailBridge.cs` 按事件评估新建或更新的卡，核对当前交付回执后唤醒直接后继。多前置需全部通过，周期扫描继续补漏。设计任务沿用文档计划，缺陷修复、编码和功能开发沿用实施计划。
- `Source/PuddingPlatform/Services/Goals/TaskGoalDispatchTransactionStore.cs` 在启动事务中复查母卡、依赖、执行人、其他会话和预留。固定流程优先，常驻 CLI 走正式指派队列，其余走 Goal。重复请求复用原结果。
- `Source/PuddingCliRuntime/CliSessionBrief.cs` 和 `Source/PuddingPlatform/Services/Tasks/TaskDiscussionService.cs` 支持系统派单回合在认领后标记交付并送验。普通协作仍需有效登记。
- `Source/PuddingPlatform/Services/Tasks/TaskInboxReader.cs` 对最新调度中需要补资料、处理时段或人员配置的卡提示负责人。缺少自动验收规则的排队交付提示签收管理员，不能当作验收通过。

## 验证

- 隔离构建及 `dotnet test` 定向回归通过。最终运行的 `Pudding.RuntimePlatform.Tests` 282 项，覆盖双前置接力、版本冲突、并发重放、执行人和收件箱。此前含验收、返修、独立复核和本地 Git 合并场景的一轮 297 项通过，两轮有重叠。
- `Pudding.AgentWebApi.IntegrationTests` 12 项、`Pudding.Components.Tests` 47 项及 `node --test TestScripts/agent-hub/peer-hub.test.mjs` 13 项均通过。宿主使用独立测试目录与测试 CLI，无真实模型调用。构建有警告，错误为 0。

## 交付边界与关联

状态为 `ready-for-external-deploy`。本次未部署或重启当前宿主，未修改存量卡、验收配置或合并权限。产品内真实派单、验收与合并仍待进程外部署后验证。可按版本关闭未启动卡的自动派发，已运行任务需单独停止。回滚程序包不改变任务数据。

关联任务中心 V2 母卡 `2fdc2fef28464b2aa082e67a7fb19faf` 和工具参数一致性卡 `32567fa30fe7408fbd6b157b24d9ce03`，本次未代为结案。
