---
title: 测试工程合并 Phase 4 解决方案覆盖与选测
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "核验工程归属和测试目录，按实际传递依赖选择合并套件。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/check-slnx-coverage.ps1, TestScripts/check-dependent-suites.ps1]
slug: changelog-test-consolidation-p4-coverage-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 解决方案覆盖与选测

- TestScripts/check-slnx-coverage.ps1 接入 run-gates.ps1 和暂存检查。检查缺失、重挂、错放、死链和 Source 下回流测试。实扫 179，主解 170、探针 8、明确排除 MiniProject。五项 run-gates 自检通过，实际 C-1/C-4 和 SLNX 通过。C-5/C-6/C-7 仍待处理，未改变白名单。保留引用登记脚本的 UTF-8 BOM，Windows PowerShell 复测无新增解析错误。
- check-staged-tests 和 check-dependent-suites 只扫描 Tests。前者删除旧 MTP 执行旁路，后者按传递影响合并筛选条件，无法映射时执行整组。13 个自动化入口中 SSH 定向命中 G1，DesktopService 命中 G4 两个组件与两套桌面测试。暂存 ListOnly 通过，引用登记 112 项和 5 个契约守卫通过。
- staged-test-baseline.json 仅移动 Web API 工程路径，原有失败名不变。套件与专项脚本另行切换。
