---
title: 资料卡「职责描述」行内编辑 + list_agents 返回描述（2026-12-20）
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "记录资料卡职责描述的行内编辑与列表字段。"
categories: [docs, changelog]
tags: [资料卡职责描, 述行内编辑与, 描述字段]
related_docs: []
related_files: [Source/PuddingCore/Abstractions/IAgentRosterProvider.cs, Source/PuddingPlatform/Services/WorkspaceAgentRosterProvider.cs, Source/PuddingPlatformAdmin/src/pages/chat/components/AgentProfilePopover.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx]
slug: changelog-2026-12-20-资料卡职责描述行内编辑与list-agents描述字段
draft: false
---

# 资料卡「职责描述」行内编辑 + list_agents 返回描述（2026-12-20）

## 需求（用户 2026-12-20 08:31 / 08:33）

1. 资料卡显示「职责描述」字段，`list_agents` 返回中要附带 `description`。
2. 资料卡里该字段不便编辑 → 增加编辑按钮，可原地编辑。

## 改动

### 后端：`list_agents` 附带 `description`

- `Source/PuddingCore/Abstractions/IAgentRosterProvider.cs`：`AgentRosterItem` 末尾新增可选位置参数 `string? Description = null`（既有构造调用不需要改）。
- `Source/PuddingPlatform/Services/WorkspaceAgentRosterProvider.cs`：`MapAgent` 把 `agent.Description` 去掉首尾空白后写入 `Description`；空白 → `null`。`list_agents` 直接序列化 `AgentRosterItem`，JSON 自动带出 `description` 字段（含 CLI 绑定的同伴）。

### 前端：资料卡「职责描述」行内编辑

`Source/PuddingPlatformAdmin/src/pages/chat/components/AgentProfilePopover.tsx`：

- 「职责描述」行右侧新增编辑按钮（`aria-label="编辑职责描述"`，仅在 `workspaceId` 存在时显示）。
- 点击进入行内编辑态：`Input.TextArea`（预填当前描述，maxLength=500）+「取消」「保存」；保存调 `updateWorkspaceAgent`，成功后 `onAgentUpdated(updated)` 回传并退出编辑态；失败在行内显示服务端 message（不退出编辑态）。
- **PUT 整份覆盖保护**：`WorkspaceAgentFileService.UpdateAgentAsync` 对 `Description` 与 7 个 Smart 角色模型字段（`ExplorerModel`…`TesterModel`）直接取 `req`（不回退旧值），因此只改描述时也要把这 7 个字段原样带回，否则会被清空。
- 关闭弹层（`close`）时复位编辑态与错误。

### 附带修复（tsc 红灯）

`Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx` 的 `@/services/platform/api` 导入在 77c0ead 合并后**重复了两份**（`npm run tsc` 报 12 个 TS2300 Duplicate identifier，exit 2）→ 合并去重。`npm run tsc` 现 exit 0。

## 测试

| 套件 | 结果 |
|---|---|
| `PuddingPlatformTests`（`WorkspaceAgentRosterProviderTests`） | **3/3**（新增 `ListAgentsAsync_MapsDescription_AndTrimsBlankToNull`：trim 后保留、空白 → null） |
| `PuddingRuntimeTests`（`MessageToolsTests` + `WorkspaceAgentsContextBuilderTests`） | **33/33**（`ListAgentsTool_ReturnsRosterFromProvider` 增断言：解析 JSON 后 `agents[0].description == "负责审计交付物"`） |
| Jest `AgentProfilePopover`（quota + description） | **2 suites / 5 tests** 通过（新增 `AgentProfilePopover.description.test.tsx` 2 条：保存成功含 Smart 字段原样带回 + 保存失败保留编辑态显示错误） |
| `npm run tsc --noEmit` | exit 0 |
| `npm run build`（含 `check-chat-bundle-budget.cjs`） | exit 0：`[chat-bundle-budget] ok sync=1398136 chat=489661 common=524939` |

## 备注

- 未部署：前端与后端改动需 `bootstrap_reboot`（含 `frontend_mode=build`）后生效。
- 状态/模型字段（`list_agents` 对 CLI 绑定同伴显示 manifest 假模型 + 恒 idle）另见卡 `e6615f31`，不在本次范围。
