---
title: PuddingStudio 部署及 DeepSeek Flash 电脑操作实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "主实例 Core 通过 Guardian 部署，真实会话验证三个锁屏拦截入口，解锁后的应用操作待验。"
categories: [docs, changelog]
tags: [computer-use, guardian, deepseek]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio真实会话电脑操作验收.md]
related_files: [Source/PuddingComputer.Windows/InteractiveDesktop.cs]
slug: changelog-studio-guardian-live-chat-20261216
draft: false
---

# PuddingStudio 部署及 DeepSeek Flash 电脑操作实测

主实例 Core 通过 Guardian 部署，真实会话验证三个锁屏拦截入口，解锁后的应用操作待验。

- 部署含 `86406d6` 的修复，保留当时已部署的 PTC 变更和前端。最终状态 `healthy`，就绪接口 200，核对 10 个文件哈希均一致。
- 新增[真实会话验收记录](../../../14_reports/2026-12-16-PuddingStudio真实会话电脑操作验收.md)。三个独立回合各调用一次工具，均返回 `desktop_locked`，无输入、无新增截图。测试助手已恢复受限模式并停用。
- 未完成计算器按键和字符映射表切换。需用户本机解锁，并在访问具体窗口时核对授权。
