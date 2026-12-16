---
title: 2026-12-08 任务看板 UI 与 Markdown 阅读体验优化
author: hyfree
date: 2026-12-08
last_reviewed: 2026-12-08
status: archived
description: "改进任务看板弹窗布局、卡片可读性、任务详情抽屉 Markdown 渲染与结构化元数据，以及新建/编辑抽屉的表单分层与预览体验。"
categories: [docs, changelog]
tags: [workspace-tasks, frontend, ui, markdown]
related_docs: [Source/PuddingPlatformAdmin/code_map.md]
related_files:
  - Source/PuddingPlatformAdmin/package.json
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/styles.ts
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.test.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskBoard.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskColumn.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskCard.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskTable.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskDetailsDrawer.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskEditorDrawer.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace/[id]/index.tsx
slug: changelog-2026-12-08-task-board-ui-markdown
draft: false
---

# 2026-12-08 任务看板 UI 与 Markdown 阅读体验优化

## 目标 / 背景

针对任务看板在日常使用中的三类明显体验问题做一次集中改进：
1. 看板弹窗嵌套 `PageContainer` 导致双页头、外层与列内双滚动条，列底色与卡片底色层级反转，卡片标题单行截断且描述直接暴露 `##`/`**` 等原始 Markdown 标记，底部显示原始内部 Agent ID。
2. 任务详情抽屉偏窄（560px）且把 20+ 个字段塞进单列 `Descriptions` 表格，长篇 Markdown 描述被压成窄条纯文本墙，难以阅读。
3. 新建/编辑抽屉将所有高级调度字段平铺展示，描述/验收标准缺少 Markdown 预览。

## 改动

- 新增 `Source/PuddingPlatformAdmin/src/pages/workspace-tasks/styles.ts`：统一任务看板与抽屉的 `antd-style` 样式，全部消费 `--pudding-chat-*` / `--pudding-status-*` 双主题 token。
- 新增 `Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.tsx` 及 `TaskMarkdown.test.tsx`：提供禁用 `rehype-raw` 的安全 Markdown 渲染组件（含 GFM 表格与 `noopener` 外链），以及面向卡片预览的纯文本清洗函数 `stripMarkdownPreview`。
- 修改 `Source/PuddingPlatformAdmin/src/pages/workspace-tasks/index.tsx`、`TaskBoard.tsx`、`TaskColumn.tsx`、`TaskCard.tsx`、`TaskTable.tsx`：
  - `TaskBoardModal` 调整为宽屏居中（`min(94vw, 1520px)`）与单层 flex 高度链，去除嵌套 `PageContainer`，消除双页头与双滚动条；
  - 页头增加工作区任务总览计数（总数、进行中、阻塞、已完成），筛选栏新增「自动调度」「仅看阻塞」「清空筛选」快捷控制；
  - 修正列与卡片表面层级、列头增加状态色点、虚拟化行距改由测量包装层 `paddingBottom` 承载；
  - 卡片支持 2 行标题、清洗后的 Markdown 摘要、柔和样式化的阻塞/失败提示条与 Agent 友好名称映射（悬停展示完整 ID）。
- 修改 `Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskDetailsDrawer.tsx`：
  - 放宽至 `min(820px, 92vw)`，重排为「完整标题与状态徽标 + 可复制短 ID → 阻塞/失败提醒与快捷恢复 → 执行进度 → Markdown 描述（支持渲染/原文切换与复制）→ Markdown 验收标准 → 2 列执行调度属性网格 → 状态流转 → Markdown 评论 → 折叠事件时间线与审计元信息 → 危险区」。
- 修改 `Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskEditorDrawer.tsx`：
  - 放宽至 `min(640px, 92vw)`，描述与验收标准支持「编辑 / 预览」切换，基础属性 2 列排布，高级路由/时间/排序字段收进默认折叠面板（编辑态存在高级配置时自动展开，`forceRender` 保证表单提交不丢值）。
- 修改 `Source/PuddingPlatformAdmin/src/pages/workspace/[id]/index.tsx`：`TaskBoardModal` 改为 `React.lazy` 按需加载，避免 `workspace-tasks` 模块渗入 `common-async` chunk。
- 修改 `Source/PuddingPlatformAdmin/package.json`：前端版本由 `6.21.0` 递增至 `6.22.0`。
- 更新 `Source/PuddingPlatformAdmin/code_map.md`：同步登记新增文件与更新后的职责。

## 验证

- TypeScript 类型检查：`.\node_modules\.bin\tsc.cmd --noEmit` — 通过（0 错误）。
- 前端单元测试：`.\node_modules\.bin\jest.cmd src/pages/workspace-tasks/ src/pages/chat/components/ChatMain.test.tsx --no-coverage` — 11 个套件、100 个用例全部通过。
- 前端生产构建与 Chat 体积门禁：`.\node_modules\.bin\max.cmd build` + `node scripts/check-chat-bundle-budget.cjs` — 通过（`sync=1391428 chat=417808 common=455366`）。
- 真实浏览器视觉复验与 Core `wwwroot/admin` 静态产物部署：未执行（需在本地部署并重启 Core 后在浏览器核对页角版本号 `v6.22.0` 与实际视觉效果）。

## 影响与回滚

- 仅涉及前端展示层（`Source/PuddingPlatformAdmin`），不改后端 API 契约、状态机语义与数据库结构。
- 回滚直接 `git revert` 本次提交并重新构建部署前端静态产物即可。
