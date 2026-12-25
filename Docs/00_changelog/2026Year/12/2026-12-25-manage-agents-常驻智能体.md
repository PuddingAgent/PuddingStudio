---
title: 2026-12-25 manage_agents 管理当前工作区常驻智能体
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "主智能体可用 manage_agents 列出、创建、修改、启停和归档当前工作区常驻智能体。"
categories: [docs, changelog]
tags: [agents, runtime, workspace]
related_docs: []
related_files: [Source/PuddingCore/Tasks/TaskCrewContracts.cs, Source/PuddingRuntime/Services/AgentTools/ManageAgentsTool.cs, Source/PuddingPlatform/Services/Agents/TaskCrewAgentService.Residents.cs, Tools/StudioCliAgents/manage-agents.schema.json]
slug: changelog-2026-12-25-manage-agents-resident
draft: false
---

# 2026-12-25 manage_agents 管理当前工作区常驻智能体

主智能体可用 `manage_agents` 列出、创建、修改、启停和归档当前工作区常驻智能体。关联任务 `69bebfcba1ec48b6b2de64c07843aef3`，基线 `ee19f63`。

## 改动

- `Source/PuddingRuntime/Services/AgentTools/ManageAgentsTool.cs` 和 `Source/PuddingCore/Tasks/TaskCrewContracts.cs` 增加五项常驻操作和公开回执。执行器沿用管理授权检查，拒绝身份注入和跨工作区写入。工具拒绝子代理回合。
- `Source/PuddingPlatform/Services/Agents/TaskCrewAgentService.cs` 及其 `.Residents.cs` 分片复用现有创建、局部更新与幂等存储。创建按工作区、调用者和操作编号去重，保留期七天。`Source/PuddingMcpHub/AgentActions.cs` 公开现有参数校验方法。
- `Source/PuddingPlatform/Services/WorkspaceAgentFileService.Management.cs` 和 `.Directory.cs` 在写锁内校验常驻身份、本人限制、CLI 归属和版本。归档沿用停用并冻结的语义。列表保留停用项，排除任务队员、已回收项和同时停用且冻结的项。版本以字符串返回，避免 JavaScript 损失精度。
- `Tools/StudioCliAgents/manage-agents.schema.json`、`pudding-hub.mjs` 同步参数与说明。更新该目录及 Runtime、Platform 的 `Services/code_map.md`。
- 在 `Tests/Pudding.RuntimePlatform.Tests/` 下扩展 `PuddingRuntime/Tools/ManageAgentsToolTests.cs`，新增 `PuddingPlatform/Services/TaskCrewAgentServiceTests.Residents.cs`。通过执行器和隔离的 SQLite、工作区文件验证操作及拒绝路径。

## 验证

- `dotnet build --no-restore` 在改前、改后均为 0 错误。改后清理并构建 RuntimePlatform 测试依赖树，仍有 2012 条警告，与基线相同。单独运行未改动的 `PuddingPipelineRouting` 项目，普通构建成功，递归 `-t:Rebuild` 触发其第 9 行引用检查。未更改该检查。干净构建后分别对 Runtime、Platform 和测试项目执行 `-t:Rebuild --no-dependencies`，均成功。
- `dotnet test --no-build --no-restore` 使用相同范围。RuntimePlatform 选取 ManageAgentsTool、TaskCrewAgentService、WorkspaceAgentFileService、WorkspaceAgentAuthoringBackend、CollaborationToolDisclosure 五组测试，99 → 108。MCP Hub 34 → 34，MCP Server 65 → 65，Host 的 LocalMcp 35 → 35。合计 233 → 242，均无失败和跳过。
- 变异前定向 14 项通过。分别跳过列表授权、把授权更新固定为开启、为每次创建生成不同的去重路由，各命中 1 项断言失败。三次恢复前后文件哈希逐一相同，重建后原 14 项再次通过。
- `node --check` 通过。Ajv 8 校验 11 个合法和 11 个非法请求符合预期。

## 未完成与回滚

本轮只创建 API 常驻智能体，未提供 CLI 安装绑定创建。未运行全仓测试或部署验证。未引入新数据表。回退本次代码提交不会撤销用户已执行的智能体操作。

## 提交门禁

首次运行 5 个项目共 205 项，204 项通过。Web 聊天信任测试读取测试目录的 `Config/agent-avatars.json` 时发生文件占用。该测试的两组参数在 MSTest 单工作线程下均通过。提交复测沿用相同测试选择和失败基线，以单工作线程运行 MSTest，避免并行夹具争用文件。
