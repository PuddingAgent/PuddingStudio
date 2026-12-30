---
title: 2026-12-16 PuddingStudio 字符映射表实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-30
status: archived
description: "核对本机窗口授权、UIA 复选框切换及恢复、三次 WGC 截图。"
categories: [docs, changelog]
tags: [computer-use, windows, uia, qa]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio电脑操作验收.md]
related_files: [Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs, Source/PuddingComputer.Worker/WindowDriver.cs]
slug: changelog-2026-12-16-studio-charmap
draft: false
---

# 2026-12-16 PuddingStudio 字符映射表实测

- 更新[电脑操作验收报告](../../../14_reports/2026-12-16-PuddingStudio电脑操作验收.md)，保存[初始](../../../20_resources/Images/computer-use/2026-12-16/05-charmap-before.png)、[展开](../../../20_resources/Images/computer-use/2026-12-16/06-charmap-expanded.png)、[恢复](../../../20_resources/Images/computer-use/2026-12-16/07-charmap-restored.png)三张窗口原图，核对每张图的 SHA-256 与存储标识。
- 隔离 Core 经本机确认后完成 3 次控件观察、2 次切换，复选框状态为 Off → On → Off，节点数为 189 → 236 → 189。测试应用已关闭。未测试聊天模型自主规划，未部署到现有桌面实例。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
