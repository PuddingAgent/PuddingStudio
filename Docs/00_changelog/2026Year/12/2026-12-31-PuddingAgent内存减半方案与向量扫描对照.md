---
title: 2026-12-31 PuddingAgent 内存减半方案与向量扫描对照
author: hyfree
date: 2026-12-31
last_reviewed: 2026-12-31
status: archived
description: "记录 Core 专用工作集减半的验收方案，以及 SQLite 向量读取的独立合成对照。"
categories: [docs, changelog]
tags: [memory, runtime, code-index, retrieval]
related_docs: [Docs/12_features/PuddingAgent内存减半改造方案-2026-12-31.md, Docs/00_changelog/2026Year/12/2026-12-16-会话块向量召回按需保留正文.md]
related_files: [Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine.Core/VectorSimilarity.cs, Source/PuddingRuntime/Services/ContextWindowManager.cs]
slug: changelog-2026-12-31-puddingagent-memory-plan-vector-scan
draft: false
---

# 2026-12-31 PuddingAgent 内存减半方案与向量扫描对照

## 改动与关联

在 master 新增 [PuddingAgent 内存减半改造方案](../../../12_features/PuddingAgent内存减半改造方案-2026-12-31.md)。按当前源码核对向量召回、Roslyn 工程选择、会话对象清理、出站请求与 SQLite 页缓存的改造入口。补充[原有会话块召回优化](2026-12-16-会话块向量召回按需保留正文.md)后仍存在的逐行数组分配对照。

## 验证与未完成部分

- 复算 192 个专用工作集样本，最近秩 P95 为 1,397.0 MiB，最高采样值 1,428.1 MiB。日志与当前工作树属于不同构建阶段，正式 A/B 需要同版基线。
- 独立临时探针执行 `dotnet build Scan.csproj -c Release` 和 Release 可执行文件。0 警告、0 错误。合成 SQLite 12,000 行，3 条读取路径各预热 3 次、计量 11 次，42/42 次 Top-30 ID 和原始分数一致。GetValue、GetBytes 和当前行借用的分配中位数依次为 47.15804、3.67192、0.00383 MiB。
- 仅交付方案，未改动产品代码、配置或活动数据库，未部署。生产查询全结果与整进程减半目标未验证，待按方案分批实现和对照回放。
- 文档校验运行 `python Tools/Docs/front_matter.py --check`，2,928 个文档不合规 0 个。两份新增文档的 37 个正文链接与 18 个元数据引用全部可解析。`python Tools/Docs/check_md_links.py` 全量检查仍有 9 处既有失效目标，均来自 12 月 30 日构建输出体积优化日志，未改动该历史文件。
