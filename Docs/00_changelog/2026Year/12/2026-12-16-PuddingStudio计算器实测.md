---
title: 2026-12-16 PuddingStudio 计算器实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "保存隔离 Core 操作 Windows 计算器的四张原始截图和权限对照结果。"
categories: [docs, changelog]
tags: [computer-use, windows, qa]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio电脑操作验收.md]
related_files: [Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs, Source/PuddingHost/Tools/ComputerObserveTool.cs]
slug: changelog-2026-12-16-studio-calculator
draft: false
---

# 2026-12-16 PuddingStudio 计算器实测

- [验收报告](../../../14_reports/2026-12-16-PuddingStudio电脑操作验收.md)记录 Worker 权限对照和真实 Windows 计算器测试。[图像目录](../../../20_resources/Images/computer-use/2026-12-16/)保存 4 张未经编辑的截图，逐一核对内容摘要。
- Release win-x64 的隔离 Core 使用正式工具调用链。3 次按键、3 次截图定位点击，计算器显示 427 + 3 = 430。未验证真实应用的人工授权与控件操作流程，未部署到正在使用的 Desktop。
