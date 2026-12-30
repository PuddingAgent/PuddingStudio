---
title: Workflow 节点规范回合、事务账本与主 Chat 回放
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: archived
description: "记录 Phase 1 第 2 项的真实节点执行、事务回滚、用量去重、权限和浏览器停止回放验收。"
categories: [docs, changelog]
tags: [studio, workflow, chat, sqlite, outbox]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md, Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md]
related_files: [Source/PuddingPlatform/Services/Pipelines/WorkflowNodeTurnQueue.cs, Source/PuddingPlatform/Data/ConversationEventOutbox.cs, TestScripts/test-main-chat-stop-replay.py]
slug: changelog-studio-workflow-canonical-turn-ledger
draft: false
---

# Workflow 节点规范回合、事务账本与主 Chat 回放

## 本次交付

- 子代理和主代理节点通过现有受理队列、租约和内置运行桥执行。节点运行、节点 ID、attempt 和校验轮次共同确定操作 ID。执行前核对工作区、隔离目录和当前租约，执行后按同一命令和运行的已提交终态取回子会话与交接结果。模型路由、工具与文件权限沿用节点配置。[节点队列](../../../../Source/PuddingPlatform/Services/Pipelines/WorkflowNodeTurnQueue.cs) · [Runtime 节点执行器](../../../../Source/PuddingRuntime/Services/Pipelines/RuntimeTaskPipelineNodeAgentRunner.cs)
- 有工作区归属的会话事实和 outbox 共用现有 SQLite 写事务。outbox 保留工作区游标、账本引用与正文散列。相同调用重投复用用量事实，冲突回执回滚整批。节点汇总沿用子代理账单。搜索、任务、流水线运行详情和节点会话回放检查工作区授权。[事务写入](../../../../Source/PuddingPlatform.Persistence/Data/ConversationEventOutbox.cs) · [权限检查](../../../../Source/PuddingPlatform.Api/Controllers/Api/WorkspaceEvidenceAccessAttribute.cs)
- 主 Chat 接受排队及执行中的停止请求，按原账户绑定主会话。取消后将停止前已提交的公开正文投影到历史。实际主会话换绑产生可重投的 `SessionSwitched`，应用成功的压缩产生 `ContextCompacted`。[会话仓库](../../../../Source/PuddingController/Services/InMemorySessionRepository.cs) · [历史投影](../../../../Source/PuddingPlatform/Services/ConversationProjector.cs)

## 验证

| 验证路径 | 结果 |
| --- | --- |
| 平台、Runtime、Web API 与宿主装配定向回归 | 分别通过 402、17、19、6 项，共 444 项。SQLite 注入 outbox 写入失败后，受理消息、命令与账本一起回滚；相同用量重投不推进游标，两次独立调用即使用量相等也各自入账。 |
| 隔离 Core、真实子代理与 Edge 主 Chat | 本机可控的流式模型驱动。节点返回实际子会话和执行结果；23 条工作区账本记录与 outbox 逐条核对，子代理的 7 token 只入账一次。点击停止产生一个取消终态；刷新显示原输入和已生成的部分回复。 |
| 主会话和 Agent Chat 的 Web API 回归 | 两组测试使用已登记的管理员，并覆盖带管理员声明的未登记账号。41 项中 40 项通过，空历史压缩后标题为空的 1 项命中[既有基线](../../../../TestScripts/staged-test-baseline.json)。 |
| 搜索、Task 与 Workflow 证据 | 同一账号获授权前返回 404，获得只读授权后可搜索并读取任务、运行和节点证据，推进节点仍返回 404。 |
| 切换与压缩 | 同一主会话换绑请求提交两次，数据库只有一条切换事件。应用、跳过以及重投压缩分别核对账本与 outbox。 |

从暂存源码及锁定版本的子模块单独构建 Core，使用现有前端静态资源复跑上述浏览器验收，结果一致。复跑时，向 `py TestScripts/test-main-chat-stop-replay.py` 依次传入候选 `PuddingAgent.exe` 和一个尚未创建的隔离目录。脚本使用临时 DataRoot、本机模型端点和 Edge，结束时回收 Core。[浏览器验收入口](../../../../TestScripts/test-main-chat-stop-replay.py) · [事务与节点集成测试](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkflowCanonicalTurnTests.cs)

Phase 1 下一项为 Core 托管外部 CLI 驱动。Claude Code 真实客户端验收继续保留待办。[施工清单](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)
