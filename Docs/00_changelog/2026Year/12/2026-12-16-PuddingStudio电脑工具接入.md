---
title: 2026-12-16 PuddingStudio 电脑工具接入
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-30
status: archived
description: "将窗口观察和单次控件操作接入 Core 工具目录与 Windows 发布包。"
categories: [docs, changelog]
tags: [computer-use, windows, runtime]
related_docs: [Docs/13_runbooks/Computer-Use.md, Docs/00_changelog/2026Year/12/2026-12-16-PuddingStudio窗口控制组件.md]
related_files: [Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs, Source/PuddingHost/ToolPackages/computer.json, Source/PuddingHost/Build/PuddingHostContent.props, Tests/PuddingHost.Tests/Tools/ComputerUseCompositionTests.cs]
slug: changelog-2026-12-16-studio-window-tools
draft: false
---

# 2026-12-16 PuddingStudio 电脑工具接入

- [解决方案](../../../../PuddingAgentNetwork.slnx)登记已独立验证的组件和测试。[宿主](../../../../Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs)注册共享会话，[电脑工具包](../../../../Source/PuddingHost/ToolPackages/computer.json)导出 [computer_snapshot 与 computer_act](../../../../Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs)。窗口图经现有视觉存储传递。[前台工具](../../../../Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs)与 Worker 共享桌面操作锁。[构建配置](../../../../Source/PuddingHost/Build/PuddingHostContent.props)单独打包 Worker。
- [宿主组合测试](../../../../Tests/PuddingHost.Tests/Tools/ComputerUseCompositionTests.cs)通过 1 项。VSTest 监听父进程时 Windows 返回拒绝访问，改用 Microsoft Testing Platform 在进程内调用原测试方法。实际装配 DesktopChild 工具目录，使用模拟执行器核对蛇形参数、缺失运行身份、主子运行隔离、图像失败后保留控件、写入结果和重复操作拦截。
- Debug 构建及发布、Release win-x64 框架依赖发布成功。两种发布目录下均检出工具清单、Worker、FlaUI、WinRT 和许可文件。实际启动两个版本的 Worker，对无效句柄的请求均返回拒绝。
- 未发布到正在运行的产品。跨进程真实写入、截图和用户确认流程待在交互式 Windows 桌面验收，详见[组件记录](2026-12-16-PuddingStudio窗口控制组件.md)和[操作手册](../../../13_runbooks/Computer-Use.md)。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
