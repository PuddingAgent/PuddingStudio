---
title: 测试工程合并 Phase 4 退役旧入口
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "核对双轨 TRX 后清理旧工程、友元声明与已失效的项目路径。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [PuddingAgentNetwork.slnx, TestScripts/test-reference-direction-gate.ps1]
slug: changelog-test-consolidation-p4-retire-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 退役旧入口

[Phase 3 验收](2026-12-20-test-consolidation-p3.md) 对应的 bf87f07 与合入点 8ac9125 树相同。删除前重算 13 份 TRX 共 15,009 条，14,978 通过、26 跳过、5 条冻结失败。10 个合并组总数逐组相等。WinUI 链接的 26 条结果在 Desktop 逐条匹配。回滚锚点为本地标签 `pre-test-consolidation-delete`。

- 清单 120 项中 4 项原位保留，115 项已合成 10 项，另退役 1 个 WinUI 链接工程。105 是合并净减量。实际从 Source 删除 95 项、Tests 删除 21 项。三个空残留目录在本工作树均不存在。
- 同步移出主解的 91 个旧条目，移除 44 条旧友元声明。浏览器证据、工具命令与目标检查样本改指向合并后的真实路径。将 4 个退役测试的引用登记迁至 G1 和 E2，沿用编译期检查。
- 已核对暂存删除的工程清单。引用登记和受影响测试由本提交的正常钩子验证。全解分组、脚本切换和全量复测留待后续步骤。
