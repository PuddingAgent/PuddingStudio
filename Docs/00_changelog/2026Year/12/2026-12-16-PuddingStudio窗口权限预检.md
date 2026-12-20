---
title: 2026-12-16 PuddingStudio 窗口权限预检
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "定位低完整性发布目录引起的跨进程窗口访问失败，增加执行前检查。"
categories: [docs, changelog]
tags: [computer-use, windows, integrity]
related_docs: [Docs/13_runbooks/Computer-Use.md]
related_files: [Source/PuddingComputer.Worker/WindowAccess.cs, Source/PuddingComputer.Worker/WindowDriver.cs, Source/PuddingComputer.WorkerTests/WorkerTests.cs]
slug: changelog-2026-12-16-window-integrity
draft: false
---

# 2026-12-16 PuddingStudio 窗口权限预检

- [Worker](../../../../Source/PuddingComputer.Worker/WindowDriver.cs)在授权和派发前调用[权限预检](../../../../Source/PuddingComputer.Worker/WindowAccess.cs)，读取实际进程令牌的完整性级别。低完整性执行器、高权限目标和无法查询令牌分别报告。未改变系统权限、窗口确认和焦点规则。
- [组件测试](../../../../Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Worker/WorkerTests.cs)通过 7 项。两个目录的 Release win-x64 Worker 可执行文件 SHA-256 相同。继承低完整性标签的目录中，执行器级别 4096，测试窗口级别 8192，预检阻止操作并给出原因。普通用户发布目录中，跨进程测试读出 9 个节点，WGC 图为 246×129，中文写入读回一致，过期值被拒绝，控件调用与窗口消息点击共触发 2 次。
- 验证使用独立测试窗口和隔离的发布副本，未替换用户正在运行的实例。真实应用和交互授权另行验收。详见[运行手册](../../../13_runbooks/Computer-Use.md)。
