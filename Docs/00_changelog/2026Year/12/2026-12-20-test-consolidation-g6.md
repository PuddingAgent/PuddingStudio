---
title: G6 Pudding.RuntimePlatform.Tests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "Runtime、Platform、记忆引擎与配置迁移共用离线测试入口。涉及进程状态的类串行执行。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g6-2026-12-20
draft: false
---

# G6 Pudding.RuntimePlatform.Tests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.RuntimePlatform.Tests`。Runtime、Platform、记忆引擎与配置迁移共用离线测试入口。涉及进程状态的类串行执行。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingRuntimeTests | 3438 | 3433 / 8 / 0 | 3433 / 8 / 0 | 3441 |
| PuddingPlatformTests | 2326 | 2339 / 1 / 0 | 2339 / 1 / 0 | 2340 |
| PuddingMemoryEngineTests | 357 | 358 / 0 / 0 | 358 / 0 / 0 | 358 |
| PuddingConfigTransfer.Tests | 7 | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| 合计 | 6128 | 6137 / 9 / 0 | 6137 / 9 / 0 | 6146 |

合并前后比对以默认输出目录的 Platform 实跑为准。与冻结版相比 Runtime 净增 3 条、Platform 新增 14 条、MemoryEngine 净增 1 条。9 条门控跳过的身份不变。旧工程隔离输出时，Platform 的默认样本和 Mcp.Cli 路径两项仍与 fb6ab89 同名失败，默认输出下两项通过。MemoryEngine 旧版的轻量压缩断言已随主线变更，本次旧工程和合并工程均通过。

目录迁移后按仓库根定位源码和默认样本。修改进程状态、重置连接池、访问共享头像和受时间限制的部分夹具用类级串行，配置迁移同样串行。旧全文索引守卫和 G2 对应守卫的友元集合精确增加新套件，保留既有项。
分组件复测还发现消息去重测试使用静态假路由，改为每个测试实例持有自己的路由。索引作用域测试使用实例临时目录，终端读写类串行运行。多处同名私有测试桩按场景命名。

追加复测的第二轮中，`DenyAndRevokeCommands_AreHandledBySystemCommandHandler` 写入共享的 `data/runtime/tool-authorizations.json` 时发生文件占用冲突。现将四条授权命令测试的存储目录按测试实例隔离并在结束时清理，保留原断言。修复后的单类 4 条全部通过，整组试跑 6137 条通过、9 条跳过，与合并前逐条一致。
