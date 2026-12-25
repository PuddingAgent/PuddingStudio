---
title: 2026-12-25 创建常驻智能体时绑定主会话并校准消息列表
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "创建和重放都要确保主会话已绑定，智能体列表和房间路由共用可投递判据。"
categories: [docs, changelog]
tags: [manage-agents, resident, session, message-fabric]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-25-manage-agents-常驻智能体.md]
related_files: [Source/PuddingPlatform/Services/Agents/TaskCrewAgentService.Residents.cs, Source/PuddingPlatform/Services/MessageFabric/WorkspaceRoomParticipantResolver.cs, Source/PuddingPlatform/Services/WorkspaceAgentRosterProvider.cs, Source/PuddingPlatform/Services/code_map.md, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/TaskCrewAgentServiceTests.Residents.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkspaceAgentRosterProviderTests.cs]
slug: changelog-2026-12-25-resident-main-session-delivery
draft: false
---

# 2026-12-25 创建常驻智能体时绑定主会话并校准消息列表

任务 `c96c52d3cdcd433bbadc85b08ec43d4e`，基线 `e05b2e0`。在[常驻智能体管理](2026-12-25-manage-agents-常驻智能体.md)上线后，未打开聊天的新智能体缺少主会话，列表却显示可接收消息，导致直接发送失败。

## 改动

- `Source/PuddingPlatform/Services/Agents/TaskCrewAgentService.Residents.cs` 先把已创建的 ID 记入幂等记录，再用 `ISessionRepository.EnsureMainAsync` 和 `IAgentMainSessionBinder.SetAgentMainSessionAsync` 绑定会话，最后读取绑定后的清单版本。重放经 `AgentMainSessionResolver` 查找有效会话，保留已有绑定，缺失时补齐。不会恢复停用或已冻结的智能体。
- 内置工具绑定失败时返回 `MainSessionBindingFailed` 和 `agent_id`，以原参数和操作编号重试。会话归属取已验证的调用者，未携带用户身份时沿用单用户会话约定。未更改模板数据，默认值为 `general-assistant`，文件服务查模板时会去掉 `global:` 前缀。
- `Source/PuddingPlatform/Services/MessageFabric/WorkspaceRoomParticipantResolver.cs` 与同级服务目录的 `WorkspaceAgentRosterProvider.cs` 共用启用、未冻结、主会话 ID 非空白的判据。同步 `Source/PuddingPlatform/Services/code_map.md`。
- `Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/` 下的 `TaskCrewAgentServiceTests.Residents.cs` 和 `WorkspaceAgentRosterProviderTests.cs` 覆盖创建后直接发消息、重试补绑、有效绑定免写、两种写入故障与列表一致性。

## 验证

- `dotnet build --no-restore` 无错误。`dotnet test --no-build --no-restore` 定向验证 RuntimePlatform 178/178、MCP Hub 34/34、MCP Server 65/65、Host LocalMcp 35/35，共 312 项通过。新增 8 项在修复前有 6 项失败，修复后全部通过。
- 分别跳过创建绑定、恢复旧列表判断、跳过重放补绑、吞掉绑定异常，依次命中 1、2、1、2 项失败断言。逐次恢复文件并核对哈希，重建后 8/8 通过。
- 独立临时测试使用真实 `InMemorySessionRepository` 和隔离 SQLite，创建后发送通知，清空测试清单绑定并重载仓库后重放。主会话和智能体 ID 保持不变，两次 `send_message` 各入队一条。两种模板 ID 在已配置模板下读取到相同提示词。该测试 1/1 通过，单独计数。

## 验证边界与回滚

未部署，未连接生产实例，未运行全仓测试。验证到通知入队，未唤醒模型。无配置或数据库结构变更，回退代码不会删除已创建的会话。未批量修改存量清单。
