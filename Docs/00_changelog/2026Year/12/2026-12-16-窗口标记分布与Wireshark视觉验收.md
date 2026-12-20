---
title: 窗口标记分布与 Wireshark 视觉验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "调整窗口标记的分布，验证 DeepSeek 在 Wireshark 里通过后台点击和滚动展开握手详情。"
categories: [docs, changelog]
tags: [computer-use, vision, deepseek, wireshark]
related_docs: [Docs/14_reports/2026-12-16-DeepSeek纯视觉操作Wireshark验收.md]
related_files: [Source/PuddingComputer.Worker/WindowVisual.cs, Source/PuddingComputer.WorkerTests/WorkerTests.cs]
slug: changelog-2026-12-16-visual-spread-wireshark
draft: false
---

# 窗口标记分布与 Wireshark 视觉验收

- [单窗编号图](../../../../Source/PuddingComputer.Worker/WindowVisual.cs)分区轮流取点，补充树形列表中的独立小箭头候选。[回归测试](../../../../Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Worker/WorkerTests.cs)覆盖密集工具栏与底部目标。
- Windows 74 项、会话 9 项、执行进程 11 项、宿主装配 1 项通过。Guardian 请求 `5c8af7c0-2698-49a4-b6db-f406affea3bc` 健康，12 个文件哈希相符。
- [真实会话验收](../../../14_reports/2026-12-16-DeepSeek纯视觉操作Wireshark验收.md)在已有回环抓包上完成两轮视觉操作。29 次快照、16 次点击投递和 9 次滚动投递，另有 3 次被拦截。确认第 6 帧的套件及证书签名，序列号首次漏一位，独立读图复核正确。尚未验证纯图形界面录制、完整证书名称和具体日期。
