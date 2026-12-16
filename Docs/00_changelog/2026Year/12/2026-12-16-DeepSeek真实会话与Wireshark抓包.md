---
title: DeepSeek 真实会话与 Wireshark 抓包
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "在已部署的 PuddingStudio 中验证 DeepSeek 自主启动、定位 Wireshark 和握手分析。"
categories: [docs, changelog]
tags: [wireshark, computer-use, deepseek]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio-DeepSeek自启动与Wireshark握手验收.md]
related_files: [TestScripts/test-studio-tls-loopback.ps1]
slug: changelog-2026-12-16-deepseek-wireshark
draft: false
---

# DeepSeek 真实会话与 Wireshark 抓包

- 新增[测试脚本](../../../../TestScripts/test-studio-tls-loopback.ps1)。限定单次本机回环 TLS 连接，临时测试证书，独立 Wireshark 配置和窗口名。解决图形进程继承输出管道导致工具结果丢失的问题。
- 当前 Core 健康，校验 10 个部署文件。最终测试轮次 6 次工具调用成功，15 帧均属于目标连接，Server Hello 和 Certificate 都在第 6 帧。握手套件与证书指纹独立核验一致。
- 实测使用启动脚本和 TShark。前台键鼠操作仍受限，未完成纯图形交互抓包验收。轮次、结果及边界见[验收报告](../../../14_reports/2026-12-16-PuddingStudio-DeepSeek自启动与Wireshark握手验收.md)。
