---
title: 2026-12-16 PuddingStudio 窗口控制组件
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "独立验证控件交互、窗口渲染、后台消息和用户输入让路。"
categories: [docs, changelog]
tags: [computer-use, windows, uia]
related_docs: [Docs/12_features/Computer-Use代码设计与分阶段施工方案-2026-10-20.md]
related_files: [Source/PuddingComputer.Connection/ComputerWindowSession.cs, Source/PuddingComputer.Worker/WindowDriver.cs, Source/PuddingComputer.Windows/DesktopInputGap.cs, Source/PuddingComputer.UIAutomation/UiaElementActions.cs]
slug: changelog-2026-12-16-computer-worker
draft: false
---

# 2026-12-16 PuddingStudio 窗口控制组件

- [窗口会话](../../../../Source/PuddingComputer.Connection/code_map.md)按运行隔离授权与单次快照，比较两次完整观察。[独立进程](../../../../Source/PuddingComputer.Worker/code_map.md)接入 [FlaUI](../../../../Source/PuddingComputer.UIAutomation/UiaElementActions.cs)、后台窗口消息和 WGC。WGC 改编自 DeepSeek Harness 5cbf6b8d614 的 WindowCapture.cs，随包保留 MIT 声明。[前台输入](../../../../Source/PuddingComputer.Windows/WindowsDesktopInput.cs)增加等待与复核。
- 验证使用 .NET 10 独立构建和 Microsoft Testing Platform。Automation 55、UIAutomation 57、Windows 51、Connection 6、Worker 5，共 174 项通过。测试窗口同进程驱动读回中文，Invoke 和消息点击累计两次，WGC 获取 246×129 PNG。
- 未完成跨进程写入和截图验收。隔离测试窗口跨进程可读到部分控件，WGC 返回拒绝访问，Invoke 结果未知，消息未触发点击。没有操作用户应用。宿主装配另行验证。
- 关联[分阶段方案](../../../12_features/Computer-Use代码设计与分阶段施工方案-2026-10-20.md)。本阶段使用短生命周期进程和私有标准流，尚未接入 Desktop 的常驻主管。
