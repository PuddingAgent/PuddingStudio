---
title: 2026-12-16 Guardian-Core-部署与多轮实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "通过 Guardian 部署 Core，并用 deepseek-flash 在原版与新版分别完成 6 轮订单核算。"
categories: [docs, changelog]
tags: [harness, guardian-core-real-turns]
related_docs: [Docs/14_reports/2026-12-16-Guardian-Core-DeepSeek-多轮对照.md, Docs/13_runbooks/Desktop-Guardian.md]
related_files: []
slug: changelog-2026-12-16-guardian-core-real-turns
draft: false
---

# 2026-12-16 Guardian-Core-部署与多轮实测

通过 Guardian 部署 Core，并用 deepseek-flash 在原版与新版分别完成 6 轮订单核算。

- 新增[部署与实测报告](../../../14_reports/2026-12-16-Guardian-Core-DeepSeek-多轮对照.md)，记录实际构建范围、回滚恢复过程、取样条件、逐轮结果与历史日志口径。本次未改产品源码。
- 关联 [Guardian 运行手册](../../../13_runbooks/Desktop-Guardian.md)。首次部署发生 I/O 故障，恢复旧包后重试，部署请求 `d835493cb00e4589aaf6319e1ec515be` 已通过稳定观察，ready 200，6 项哈希一致。
- 验证覆盖每版 20 次主模型请求、12 次成功 shell 调用。两版 6/6 批结果正确，截断从 6/12 降至 2/12，受理至完成的中位耗时从 5.43 秒降至 4.21 秒。已归档会话并移除临时智能体的工作区引用。
- 未验证大历史会话和相同预热条件下的持续收益。样本内前两轮变慢，原版有一轮工具耗时偏高。
