---
title: CLI 同伴按短 ID 读取任务和查看首选待办
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-30
status: archived
description: "同伴可按唯一前缀查询本人有权读取的卡。首选本人的 Ready 卡仅供查看，留言仍需有效指派。"
categories: [docs, changelog]
tags: [hub, cli, tasks]
related_docs: []
related_files: [Source/PuddingAgentHub.Contracts/HubScope.cs, Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs, Source/PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs, Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/StudioPeerHubTests.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/SqliteWorkspaceTaskStoreTests.cs]
slug: changelog-peer-task-get-short-id-2026-12-20
draft: false
---

# CLI 同伴按短 ID 读取任务和查看首选待办

关联任务 `8fb9d59b30914272a6c2a162b40c817d`。

- [任务讨论服务](../../../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs) 在本轮可读范围内匹配 8 至 31 位十六进制前缀，32 位按完整 ID 查询。绑定回合先限定到该卡。未指派且首选本人的 Ready 卡返回完整 ID 和 `readOnly=true`。查询不触发调度，不创建指派记录。
- [宿主](../../../../Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs) 通过[后端 Hub 错误码](../../../../Source/PuddingAgentHub.Contracts/HubScope.cs) 区分格式错误、越出本轮、歧义、已结束和未指派。只有宿主已绑定该 ID 时才能区分卡不存在与已不归本人。未绑定时，私有卡与不存在的卡都返回 `TaskNotFoundOrNotYours`。歧义不返回候选列表。
- 留言继续使用完整 ID，在事务内复核当前指派，保留重试去重和每轮限额。

## 验证

在独立工作树构建后，用 VSTest 运行 [SQLite 任务存储测试](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/SqliteWorkspaceTaskStoreTests.cs) 25 项和 [CLI 同伴 Hub 集成测试](../../../../Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/StudioPeerHubTests.cs) 12 项，全部通过。集成测试使用本地 ACP 夹具、真实 MCP 子进程和命名管道。

本次未部署，未修改 CLI 工具说明，未增加可选的待办列表。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
