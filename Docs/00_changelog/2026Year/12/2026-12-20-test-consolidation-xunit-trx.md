---
title: 提交门禁识别 xUnit 的重复失败通知
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "提交门禁按 TRX 结果核对 xUnit 的运行级失败通知。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [TestScripts/check-staged-tests.ps1, TestScripts/test-staged-trx.ps1]
slug: changelog-test-consolidation-xunit-trx-2026-12-20
draft: false
---

# 提交门禁识别 xUnit 的重复失败通知

任务 `4bf011783ecb41529321d4cb6826bef7`。合并 G4 时，原 DesktopService 工程的 433 条定向用例有 1 条已登记失败。xUnit 同时报出同名的 `RunInfo Error`，原解析器在读取已知失败前把完整执行误判为中断。

仅在 VSTest 退出码为 1、xUnit 适配器和失败结果的 ID 对应、完整显示名逐字一致时，匹配一次标准的 `[FAIL]` 通知。仍将失败用例交给原基线检查。未改动已知失败名单、用例选择或退出码要求。

`pwsh -File TestScripts/test-staged-trx.ps1` 验证失败名保留，并验证 7 个反例。另回放旧工程 433 条和合并工程 1,928 条的真实 TRX，均保留原失败名。额外含一条边界失败的 TRX 也正确返回两个失败名。

复核时发现，动态声明的解析函数让 C-6 多报 2 个无法解析的命令。回归脚本改为直接调用函数体的脚本块，Windows PowerShell 和 pwsh 均通过，C-6 计数恢复至 G2 基线。
