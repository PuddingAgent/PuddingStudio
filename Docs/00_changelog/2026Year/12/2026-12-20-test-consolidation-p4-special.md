---
title: 测试工程合并 Phase 4 专项验证脚本切换
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "八个专项脚本使用合并工程的组件标签与 VSTest TRX。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/Invoke-ComponentSuite.ps1, TestScripts/test-operator-api.ps1]
slug: changelog-test-consolidation-p4-special-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 专项验证脚本切换

- TestScripts 下的插件、原型、工作区事件、算子、插件 Agent、模型评估、目标组件与变异脚本全部改走 dotnet test。Invoke-ComponentSuite.ps1 共用隔离输出，每次调用校验独立 TRX，零执行不通过。变异验证需看到真实的失败用例。
- PowerShell 语法解析通过。43 处专项选择均能匹配四个目标套件的组件标签。test-operator-api.ps1 实跑 5 组 95 条通过，含真实 Worker。其余专项做静态核对及所属套件全量验证，未运行会修改业务源码的变异流程。
