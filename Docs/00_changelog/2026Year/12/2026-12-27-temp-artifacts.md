---
title: 临时产物登记与回收工具
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: archived
description: "为任务 #450 增加隔离登记、过期回收、用量预警和只读盘点。"
categories: [docs, changelog]
tags: [artifacts, cleanup, git]
related_docs: [Docs/13_runbooks/Temp-artifacts.md]
related_files: [Tools/Dev/temp_artifacts.py, Tools/Dev/artifact_handles.py, Tools/Dev/artifact_inventory.py, TestScripts/test-temp-artifacts.py]
slug: changelog-temp-artifacts-2026-12-27
draft: false
---

# 临时产物登记与回收工具

2026-12-27 为 #450 新增 `Tools/Dev/temp_artifacts.py`、同目录 artifact_inventory.py 和 artifact_handles.py，复用工作树身份核验和互斥锁。同步 Tools、TestScripts 代码地图与[使用手册](../../../13_runbooks/Temp-artifacts.md)。

- `py -X utf8 TestScripts/test-temp-artifacts.py -v` 在独立 Git 仓库通过 12/12 项，覆盖过期、验收、占用、脏目录、重解析点、硬链接、登记篡改及预警。
- 主仓执行 reclaim --dry-run 及 guard，候选 0 项。未对真实产物执行删除。现有生产者未自动接入，任务验收由负责人确认。

- 盘点补充见[只读报告](../../../14_reports/2026-12-27-temp-artifacts.md)。scan 检查 34 棵工作树，D 盘 1,018 项，无登记可回收目录。
- #450 安全复核新增空筛选条件、只读文件、父级嵌套仓库保护。更新 Tools/Dev/temp_artifacts.py、TestScripts/test-temp-artifacts.py 与手册。重跑同一测试命令 15/15 通过。全量 Front Matter 检查 2,737 篇合规。链接检查 22 个已有目标缺失，均指向未初始化的 external/references/claude-reviews-claude 子模块，失效锚点 0。
