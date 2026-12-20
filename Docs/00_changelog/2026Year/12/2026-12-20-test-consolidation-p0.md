---
title: 测试工程合并 Phase 0 基线与共享设施
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "冻结 120 项旧工程清单，准备共享夹具、测试辅助库和依赖方向白名单。"
categories: [docs, changelog]
tags: [tests, consolidation, baseline]
related_docs: [Docs/10_conventions/组件化交付规程.md]
related_files: [TestScripts/measure-consolidation-baseline.ps1, Tests/Pudding.TestCommon/Pudding.TestCommon.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-p0-2026-12-20
draft: false
---

# 测试工程合并 Phase 0 基线与共享设施

任务 `4bf011783ecb41529321d4cb6826bef7`，基准 `fb6ab89`。新工作树有 284 个受版本控制的工程，初始化 GM 子模块后共 288 个，主解 211 个。方案中的另 2 个是临时构建副本。

- [TRX 清单](../../../14_reports/2026-12-20-test-consolidation-baseline.json)覆盖 119 个可运行工程（73 VSTest、46 MTP）和 1 个手工冒烟程序。按 `TestCategory!=Live` 汇总 15,012 条，14,973 通过、26 跳过、13 失败。6 条需外部服务的 Live 只做发现。参数化测试按 TRX 展开，保留失败全名。WinUI 测试工程链接 Desktop 源文件，实跑 26 条，退役前需核对重叠。
- `TestScripts/measure-consolidation-baseline.ps1` 按 Build、Run、Report 采集。需 GM 子模块、已构建的管理端和 win-x64 还原目标。插件集成使用隔离目录的 Worker 和 Fixture。部分既有失败与缺少 TypeScript 提取依赖、MCP 探针固定路径、文档元数据有关，未改业务或豁免清单。
- `Tests/Pudding.TestCommon` 编译 0 警告、0 错误。临时探针验证生产依赖闭包、同进程其他组件隔离、禁止项命中、等待超时和可调时钟。共享 Unicode 样本在两个输出目录的 SHA-256 与源文件一致。分词套件 24 通过、9 跳过，Core 定向 3 条均因缺少词表跳过。
- 以待合并工程直接引用的生产和示例项目为范围，109 项预检通过，保留已有 11 项，新增 98 项。登记门禁覆盖 114 项，5 个契约守卫均通过。主解加漏挂测试的扩展构建 0 错误。
- `TestScripts/run-gates.ps1` 退出 1。C-1/C-4 通过。对原版 TestScripts 复测同样得到 C-5 的 7 个 PowerShell 版本冲突、C-6 的 6 处 `-NoProxy` 参数错误和 C-7 的 `report-work-references.ps1` 解析失败。未修改这些脚本，尚需单独处理。
