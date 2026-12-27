---
title: D 盘临时产物只读盘点（2026-12-27）
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: active
description: "34 棵工作树中 D 盘临时目录逻辑大小约 29.61 GiB，安全回收候选为空。"
categories: [docs, reports]
tags: [artifacts, cleanup, git]
related_docs: [Docs/13_runbooks/Temp-artifacts.md]
related_files: [Tools/Dev/temp_artifacts.py, Tools/Dev/artifact_handles.py, Tools/Dev/artifact_inventory.py, TestScripts/test-temp-artifacts.py]
slug: reports-temp-artifacts-2026-12-27
draft: false
---

# D 盘临时产物只读盘点（2026-12-27）

#450 于北京时间 20:02 至 20:04 按[操作手册](../13_runbooks/Temp-artifacts.md)运行 `py -X utf8 Tools/Dev/temp_artifacts.py scan --top 0`，筛选 D 盘并按逻辑字节降序排列。34/34 棵工作树检查完成，读取错误 0。共 1,039 项、48,812,854,549 字节，D 盘 1,018 项、31,789,172,305 字节。构建期间大小会变化，硬链接可能重复计量，忽略重解析点。

## D 盘前十项

| 工作树末级名 | 相对路径 | GiB |
|---|---|---:|
| task446 | .work/task446 | 7.904 |
| 主仓 | temp/build/guardian | 4.576 |
| 010dfa29-a1-c4b0ea | .work/task446 | 2.641 |
| arch-phase3 | .work/phase3 | 2.475 |
| 主仓 | Source/PuddingPlatformAdmin/node_modules | 1.118 |
| baseline-5b1bcb1 | Source/PuddingPlatformAdmin/node_modules | 1.107 |
| merge-444 | Source/PuddingAgent/bin | 1.033 |
| merge-444 | Tests/Pudding.AgentWebApi.IntegrationTests/bin | 0.885 |
| 主仓 | temp/build/winui3 | 0.848 |
| merge-444 | Tests/Pudding.RuntimePlatform.Tests/bin | 0.769 |

## 安全回收清单

**空，预计释放 0 字节，实际删除 0 项。** 查验 34 棵工作树登记共 0 条。主仓运行 `reclaim --dry-run` 返回空数组、total_bytes 为 0、errors 为 false。同期 `guard` 测得 D 盘可用 325,910,577,152 字节，高于默认 60 GiB 下限。未登记目录无法证明任务已结束和文件归属，全部保留。Guardian 和 WinUI 可能承载运行实例，禁止根据排名清理。建议后续构建先登记独立的临时缓存，再由负责人确认停用。
