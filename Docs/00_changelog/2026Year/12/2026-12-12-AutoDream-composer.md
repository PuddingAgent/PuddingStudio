---
title: 聊天余额常显与回复信息精简
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "聊天余额常显与回复信息精简"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatformAdmin/src/pages/chat/studio/StudioHeader.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/IntentConsole.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/ProviderBalanceIndicator.tsx, Source/PuddingPlatformAdmin/src/pages/chat/types.ts, Source/PuddingPlatformAdmin/src/pages/chat/hooks/useSessionEventProjection.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/MessageRow.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/execution-flow/TurnStatsLine.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/AgentMessageBubble.tsx, Source/PuddingPlatformAdmin/src/pages/chat/styles/agent.styles.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/AgentMessageBubble.test.tsx, Source/PuddingPlatformAdmin/package.json]
slug: changelog-auto-dream-composer
draft: false
---

# 聊天余额常显与回复信息精简

前端 6.43.0 将当前服务商余额移到输入区上下文圆环旁。支持查看详情与刷新。终态消息按回合展示实际首个 Token 延迟和用量，缺失时不推测。正文增加气泡边框，消息动作集中到更多按钮，有正文时不重复显示等待反馈条。

类型检查和隔离生产构建通过。8 组聊天测试中 7 组通过，另一组补齐菜单测试替身后 38 项单独重跑通过。历史消息没有计时字段时省略延迟，未计算逐条金额。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
