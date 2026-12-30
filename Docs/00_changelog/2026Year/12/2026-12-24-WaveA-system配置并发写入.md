---
title: 2026-12-24 WaveA 共享 system.json 写入保护
author: hyfree
date: 2026-12-24
last_reviewed: 2026-12-24
status: archived
description: "本机 MCP、任务调度和存储策略在同一进程内串行读改写 system.json，防止并发保存覆盖其他字段。"
categories: [docs, changelog]
tags: [mcp, configuration, concurrency]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-24-WaveA-MCP设置前端修复.md, Docs/14_reports/2026-12-24-MCP全链代码审计报告.md]
related_files: [Source/PuddingCore/Configuration/SystemJsonWriteGate.cs, Source/PuddingHost/Hosting/LocalMcpSettingsStore.cs, Source/PuddingPlatform/Services/Scheduling/TaskSchedulerControlService.cs, Source/PuddingPlatform.Maintenance/Services/StorageManagement/StorageRetentionPolicyService.cs, Tests/Pudding.Core.Tests/PuddingCore/Configuration/SystemJsonWriteGateTests.cs, Tests/PuddingHost.Tests/Hosting/LocalMcpSettingsTests.cs]
slug: changelog-2026-12-24-wavea-system-json-gate
draft: false
---

# 2026-12-24 WaveA 共享 system.json 写入保护

承接[上一轮修复](2026-12-24-WaveA-MCP设置前端修复.md)的跨模块并发问题，关联任务 `64cbaf0b77ad4255b67bd63efb7aba1e`、[审计报告](../../../14_reports/2026-12-24-MCP全链代码审计报告.md) P2-3。

## 改动

- [SystemJsonWriteGate](../../../../Source/PuddingCore/Configuration/SystemJsonWriteGate.cs) 将读取最新配置、修改及原子替换串行化。回调自行解析和格式化，异步调用链内重入直接报错。复用 `AtomicFileWriter` 的唯一临时文件、Windows 共享冲突有限重试及失败清理。更新 [Core 地图](../../../../Source/PuddingCore/code_map.md)。
- [本机 MCP](../../../../Source/PuddingHost/Hosting/LocalMcpSettingsStore.cs)、[调度策略](../../../../Source/PuddingPlatform/Services/Scheduling/TaskSchedulerControlService.cs)和[存储策略与清理完成时间](../../../../Source/PuddingPlatform.Maintenance/Services/StorageManagement/StorageRetentionPolicyService.cs)共用入口。存储版本校验在锁内，调度热加载等待和缓存刷新在锁外。

## 验证与边界

- `dotnet test` 定向运行 `SystemJsonWriteGateTests`、`AtomicFileWriterTests`，10/10 通过。Host 定向 46/46 通过，含三个服务四个写入口同时保存、未知字段保留及调度热加载。
- Host 全量 535/536，唯一失败为[已有基线](../../../../TestScripts/staged-test-baseline.json)中的 `BootstrappedSecurityJson_IsTheJwtConfigurationSource`。排除该项后复跑 535/535。
- 放宽到两个并发写入者，第二个字段断言期望 2、实际为空。去掉重入标记，期望 `InvalidOperationException`、实际 `OperationCanceledException`。MCP 恢复旧独立锁，端口期望 15000、实际为 null。三次变异均已复原并复测。
- 只保护同一进程内使用该入口的写操作。未进行跨进程互斥、运行中实例部署或真实数据验证。
