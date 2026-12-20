---
title: 2026-12-16 PTC 独立组件与 Windows 隔离验证
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "交付独立 PTC 执行器与 Windows Worker，在合成宿主上验证 TypeScript 依赖编排、并行读取、顺序提交和取消。"
categories: [docs, changelog]
tags: [ptc, tools, windows, runtime]
related_docs: [Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md, Docs/10_conventions/组件化交付规程.md]
related_files: [Source/Pudding.Ptc/PtcRunner.cs, Source/Pudding.Ptc/Windows/IsolatedProcess.cs, Source/Pudding.PtcTests/PtcProcessTests.cs]
slug: changelog-2026-12-16-ptc-isolated-worker
draft: false
---

# 2026-12-16 PTC 独立组件与 Windows 隔离验证

## 改动与关联

按 [PTC 设计方案](../../../12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md)和[组件化交付规程](../../../10_conventions/组件化交付规程.md)新增 [Source/Pudding.Ptc](../../../../Source/Pudding.Ptc/code_map.md) 与 [Source/Pudding.PtcTests](../../../../Tests/Pudding.Components.Tests/code_map.md)。组件提供冻结 SDK、双向校验、共享预算、有界并发、独占屏障、顺序提交和排空状态。真实 Worker 逐程序启动，先核验私有包、[LPAC](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer) 令牌和 Job 限制，再运行启动探针。

## 验证

- Windows x64、.NET 10 独立构建组件和测试均为 0 警告、0 错误。用 Microsoft.Testing.Platform 直接运行测试程序集并输出 TRX，46 项通过，失败和跳过均为 0。此环境的 VSTest 测试宿主访问父进程失败，未用它判定通过。
- 实际执行带类型标注的程序，先独占发现再调用两个并行工具，仅返回汇总。受控测试还覆盖并发 4、串行 1、逆序完成、等待、回调卡住、死循环、网络拒绝、无环境凭据、脚本占用锁及进程退出。一次本机新进程从启动到 ready 用时 415 ms，届时峰值工作集 34,525,184 字节，未计首次离线复制，不能据此推断模型端收益。
- 检索组件中的上层程序集名为 0 命中。向组件及测试工程分别注入额外项目引用，MSBuild 按预期以 PTC001、PTC002 拒绝。

## 范围与未完成部分

本次使用固定哈希的本机 Node 24.21.0 离线副本，仓库未包含二进制。Worker 按启动需要保留 registryRead 能力。未验证产品安装包分发、普通可写工作区、真实授权与审计、双主循环或真实 DeepSeek 成本。工具宿主为测试替身，未启用产品模式，未改运行数据或部署。
