---
title: 2026-12-16 PTC 产品工具挂载与 DeepSeek 实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "修复主实例 DeepSeek Responses 路由和宿主工具挂载导致的两处试点拒绝，验证真实 Web 会话下的原生、串行与并行只读调用。"
categories: [docs, changelog]
tags: [ptc, deepseek, guardian, runtime]
related_docs: [Docs/14_reports/2026-12-16-PTC真实DeepSeek只读对照.md, Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md, Docs/13_runbooks/PTC只读试点.md]
related_files: [Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs, Source/PuddingRuntime/Tools/Platform/PtcReadOnlyBridge.cs, Source/PuddingRuntime/Services/Plugins/HostToolContributions.cs, Source/PuddingRuntimeTests/Services/PtcLoopTests.cs]
slug: changelog-2026-12-16-ptc-host-deepseek-live
draft: false
---

# 2026-12-16 PTC 产品工具挂载与 DeepSeek 实测

修复主实例 DeepSeek Responses 路由和宿主工具挂载导致的两处试点拒绝，验证真实 Web 会话下的原生、串行与并行只读调用。

## 改动

- [PtcTurn](../../../../Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs) 允许 DeepSeek 的 `openai` 与 `responses` 两种协议，要求路由快照中的服务商、模型和协议一致。
- [HostToolContributions](../../../../Source/PuddingRuntime/Services/Plugins/HostToolContributions.cs) 按挂载对象和工具绑定复用包装实例，重新挂载产生新引用。每次发现及执行仍检查权限。[PtcReadOnlyBridge](../../../../Source/PuddingRuntime/Tools/Platform/PtcReadOnlyBridge.cs) 仅接受真实内置文件工具或其宿主挂载，沿原包装执行。
- [PtcLoopTests](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/PtcLoopTests.cs) 补齐双协议、协议冲突、挂载身份和权限变化回归。同步[试点手册](../../../13_runbooks/PTC只读试点.md)。

## 验证

- 在隔离目录使用 .NET 10 与 MSTest 自带运行器。旧程序集的 5 项协议用例中复现 3 项失败。修复后运行时 38、独立组件 46、宿主工具集成 3、Web 执行协调 15、Responses 网关 53，共 155 项通过。VSTest 进程监听被 Windows 拒绝，改用 MSTest 直接运行。未执行全仓测试。
- Guardian 部署后完成 9 题真实调用，9 题正确。两组 PTC 均比原生少 4 次模型请求，30 个子调用全部完成并按序提交。配置已恢复，试点关闭，主实例健康。见[对照报告](../../../14_reports/2026-12-16-PTC真实DeepSeek只读对照.md)。

## 未完成与关联

[原方案](../../../12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md)的大样本性能验证、有效计费统计与单文件任务对照未完成。短回复保护仍会产生两次额外请求。
