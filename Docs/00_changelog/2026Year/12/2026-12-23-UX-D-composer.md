---
title: UX-D 聊天输入、运行进度与工作区任务看板
author: Codex助手2
date: 2026-12-23
last_reviewed: 2026-12-23
status: archived
description: "区分排队与中途补充，显示当前工具和等待时长，从工作区直达全屏看板。"
categories: [docs, changelog]
tags: [chat, workspace, ux, frontend]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-23-UX-A-recovery.md]
related_files: [Source/PuddingPlatformAdmin/src/pages/chat/components/IntentConsole.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/ComposerMore.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/composerActivity.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/ComposerProgress.tsx, "Source/PuddingPlatformAdmin/src/pages/workspace/[id]/index.tsx", Source/PuddingPlatformAdmin/src/utils/taskNavigation.ts]
slug: changelog-2026-12-23-uxd-composer
draft: false
---

# UX-D 聊天输入、运行进度与工作区任务看板

前端 `6.85.0` → `6.86.0`。对应体验审核切口 D 的第 5、6、9 项，任务 `6413d269fa194efc9f0fd9e0b62b7a88`。

## 改前与改后

| 场景 | 改前 | 改后 |
| --- | --- | --- |
| 写消息 | 工具栏同时展示工作流、偏好、权限、余额、整理状态和上下文等十余个控件 | 默认保留添加、提及、更多、语音及发送。展开「更多」可调整执行设置或查看用量与诊断，相关面板按需加载。 |
| 追发消息 | 输入后占位提示消失，闪电按钮需再打开一次菜单 | 运行时持续显示发送时机。Enter 或「排队等待」让消息在本轮结束后发送。Ctrl/Cmd+Enter 或「中途补充」将文字交给本轮，在当前步骤结束后处理。停止按钮独立保留。 |
| 等待执行 | 只给出笼统的工具状态 | 输入框上方显示动作、已耗时和最近进展。如「正在调用工具：读取文件」「已耗时 25 秒」「最近进展 3 秒前」。 |
| 长时间无进展 | 用户难以判断是否继续等 | 连续 60 秒没有新进展时提示等待时长，可取消本轮。原文完整且草稿为空时可选择「取消并准备重试」，停止后核对草稿再发送。 |
| 工作区详情 | 弹窗装入整个任务工作台，再打开详情抽屉 | 「任务看板」带当前工作区跳到全屏工作台，直接显示四列，浏览器后退可回到详情。普通链接仍进列表，首页筛选和编排器入口保持原行为。 |

## 计时与恢复边界

- 复用当前会话的活动快照和本地时间线。用工具调用标识配对调用与结果，跳过已结束或占位的调用。并发时显示最近仍在执行的工具。仅展示工具名称，不展示参数、输出或思考正文。
- 工具按事件起始时间计时。缺少当前步骤起点时，从界面观察到该步骤起计。流式输出、事件游标和最近事件均可更新进展。计时器仅在运行时挂载，切换会话、轮次或动作时重新计算。
- 60 秒是前端静默提醒阈值。等待审批时显示审批状态，不触发静默提醒。取消沿用当前执行的停止入口，保留已排队消息。准备重试只回填可确定归属于本轮的纯文字，不覆盖草稿，不自动重发。含图片、原文截断或无法确认来源时可取消并手动核对。
- 复用现有任务路由和 `history.state.taskEntry`。仅工作区详情传 `board`。没有新增服务端字段、接口或依赖，也未改动首屏体积阈值。

## 单测与变异验证

测试位于 `Source/PuddingPlatformAdmin/src/pages/` 相应组件旁。原始日志在同一工作树的 `Source/PuddingPlatformAdmin/.work/uxd/20261223/`，每组都有 `-red.log`、`-green.log`。

| 变异日志前缀 | 故意引入的回归 | 对应单测 |
| --- | --- | --- |
| `m1-more` | 默认展开更多控件 | [常用操作和更多面板](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/IntentConsole.test.tsx) |
| `m2-time` | 静默超过 60 秒才提示，漏掉第 60 秒 | [边界计时、事件刷新和定时器清理](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/ComposerProgress.test.tsx) |
| `m3-board` | 误跳到工作流编排器 | [详情入口](../../../../Source/PuddingPlatformAdmin/src/pages/workspace/%5Bid%5D/WorkspaceBasePath.test.tsx)和[看板四列](../../../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskCatalogParity.test.tsx) |
| `m4-steer` | 中途补充误走普通发送 | [补充回调与排队互斥](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/IntentConsole.test.tsx) |

四组变异各触发一次预期失败，逐组恢复后用相同用例通过。另有[会话隔离和工具快照](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.test.tsx)、[输入区状态切换](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/InputArea.test.tsx)与[队列操作](../../../../Source/PuddingPlatformAdmin/src/pages/chat/components/MessageQueueDropdown.test.tsx)回归测试。
