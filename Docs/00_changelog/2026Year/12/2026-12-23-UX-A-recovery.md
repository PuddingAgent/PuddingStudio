---
title: UX-A 错误提示与未送达消息检查
author: hyfree
date: 2026-12-23
last_reviewed: 2026-12-23
status: archived
description: "聊天、任务和管理页面按故障原因给出下一步操作，支持在当前会话检查未送达消息。"
categories: [docs, changelog]
tags: [chat, ux, frontend]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-23-UX-A-approval.md]
related_files: [Source/PuddingPlatformAdmin/src/taskPresentation/index.ts, Source/PuddingPlatformAdmin/src/components/RecoveryMessage.tsx, Source/PuddingPlatformAdmin/src/requestErrorConfig.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/DeliveryCheck.tsx]
slug: changelog-2026-12-23-uxa-recovery
draft: false
---

# UX-A 错误提示与未送达消息检查

聊天、任务和管理页面按故障原因给出下一步操作，支持在当前会话检查未送达消息。

- 前端版本升至 `6.83.0`。在 `Source/PuddingPlatformAdmin/src/taskPresentation/index.ts` 识别任务冲突、执行结果缺失、投递失败、额度不足和登录失效等情况。公共组件 `src/components/RecoveryMessage.tsx` 提供操作入口，默认折叠错误标识。
- 在 `src/pages/chat/components/DeliveryCheck.tsx` 按需检查当前工作区和会话返回的最多 200 条记录。读取失败可以重新检查，用户可复制原文，系统不自动重发。测试显式导入 React，修复两处 JSX 渲染失败。
- 独立规则 13 项通过，界面文案扫描 674 个文件、0 命中。类型与工程边界检查、生产构建及体积检查通过。相关 Jest 29 套 362 项通过，进程延迟退出后返回 0。单独检查投递组件的两项测试通过，未报告未关闭的句柄。
- 核对只读操作、审批详情折叠、任务冲突、未知错误四组变异日志，均在变异后失败、恢复后通过。证据位于工作树的 `.work/uxa/20261223/`。
- 两份 UX-A 日志的文档头校验通过。全量文档链接检查发现 22 处既有引用指向本工作树未检出的 `external/references/claude-reviews-claude` 子模块，涉及的文档与子模块均未改动。
- 关联任务 `55cb260664ed4f5db89b756ee8338e88`，前序变更见[审批卡记录](2026-12-23-UX-A-approval.md)。未部署、未重启 Core，未做在线端到端验收。
