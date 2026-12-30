---
title: 2026-11-30 FTS 直读 canonical ChatMessages 语料与 no_corpus 契约
author: hyfree
date: 2026-11-30
last_reviewed: 2026-11-30
status: archived
description: "解决 2026-09-21 起私有 logs/messages/*.md 停写导致 query_session_logs(fts=true) 长期恒空的问题：RawSessionLogService.GrepFtsAsync 改为优先按需物化并索引 canonical ChatMessages，同日无 canonical 记录的会话回退旧版 .md，无语料时显式返回 no_corpus。同时完成 2e502a8 转录身份修复的 DB 端后代样本验收。"
categories: [docs, changelog]
tags: [fts, session-logs, canonical-transcript, no_corpus, mutation-test]
related_docs: [Docs/14_reports/2026-11-27-会话转录身份丢失与FTS语料缺失.md]
related_files: [Source/PuddingPlatform.Maintenance/Services/RawSessionLogService.Fts.cs, Source/PuddingRuntime/Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs, Source/PuddingPlatformTests/Services/RawSessionLogFtsTests.cs, Source/PuddingRuntimeTests/Tools/QuerySessionLogsToolTests.cs]
slug: changelog-2026-11-30-fts-canonical-chatmessages-corpus
draft: false
---

# 2026-11-30 FTS 直读 canonical ChatMessages 语料与 no_corpus 契约

## 目标 / 背景

- 2026-11-27 诊断报告（[2026-11-27-会话转录身份丢失与FTS语料缺失.md](../../../14_reports/2026-11-27-会话转录身份丢失与FTS语料缺失.md)）证实：自 2026-09-21 起主链路切到 `ConversationProjector`，不再写私有 `logs/messages/<day>/<sessionId>.md`，而 `RawSessionLogService.GrepFtsAsync` 仍只读该目录，导致近两月 FTS 检索恒空。
- 同日提交的转录身份修复（`2e502a8`）已完成部署，但尚缺重启后写入 `ChatMessages` 的后代样本核验。

## 改动

- `Source/PuddingPlatform/Services/RawSessionLogService.Fts.cs`：
  - 按 `ConversationCatalogs` 约束 `(WorkspaceId, AgentId)` 后，利用 `IX_ChatMessages_SessionId_CreatedAt` 查询区间内 canonical `ChatMessages` 水位（`Count / MinId / MaxId`）。
  - 仅在水位变化时，按 `(workspace, agent)` 哈希隔离目录原子物化分片到 `<DataRoot>/fulltext-index/canonical-session-corpus/<scopeHash>/<day>/<sessionId>.md`，再由 `IFullTextSearchEngine`（Lucene + Jieba）增量建索引并检索；避免重复重写未变更会话，并在子秒连续写入时推进 mtime 防止漏刷。
  - 同日未出现在 canonical 分片的会话继续回退检索旧版 `logs/messages/<day>/*.md`，同会话不重复命中。
  - 日期范围内既无 canonical `ChatMessages` 也无旧版 `.md` 时，显式返回 `status="no_corpus"`、`coverage="no_corpus"` 与诊断错误文本，不再静默返回 `no_match`。
- `Source/PuddingRuntime/Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs`：按 `Coverage` 准确输出 `scope`（`fts_canonical_messages` / `fts_canonical_and_md_logs` / `fts_no_corpus` / `fts_md_logs`）与对应的 `note`。
- `Source/PuddingPlatformTests/Services/RawSessionLogFtsTests.cs`：新增 5 条用例，覆盖 canonical 检索（含空 `AgentInstanceId` 历史行与工作区隔离）、增量刷新、`no_corpus` 判定、canonical+legacy 混合去重与 Jieba 中文多词检索。
- `Source/PuddingRuntimeTests/Tools/QuerySessionLogsToolTests.cs`：新增 1 条用例，覆盖工具层 `indexed_canonical` 与 `no_corpus` 的 `scope`/`note` 透传。
- `Docs/14_reports/2026-11-27-会话转录身份丢失与FTS语料缺失.md`、`Source/PuddingPlatform/code_map.md`、`Source/PuddingRuntime/code_map.md`：补充 §13 验收与修复结论并就地更新索引。

## 验证

- **DB 端后代样本只读验收（`2e502a8`）**：只读查询 `D:\Data\databases\pudding_platform.db`（`mode=ro`），重启（2026-11-27 09:11:29）后的 5/5 条 agent 行（`Id=18568, 18569, 18571, 18573, 18575`）均携带 `AgentInstanceId = default.global_general-assistant.6a8`。
- **单元测试**：
  - `RawSessionLogServiceTests`：**24/24 通过**（4 s）
  - `QuerySessionLogsToolTests`：**11/11 通过**（138 ms）
- **三锚变异取红（`RawSessionLogService.Fts.cs`）**：
  - M1 禁用 canonical 分支 → 4 红 / 9 绿（全部 4 条 canonical 用例变红，既有 legacy/契约用例保持绿）
  - M2 `no_corpus` 改回 `no_match` → 1 红 / 12 绿（仅 `Fts_NoCorpusInDateRange_ReturnsNoCorpus_NotSilentNoMatch` 变红）
  - M3 移除同会话 legacy 去重条件 → 1 红 / 12 绿（仅 `Fts_CombinesCanonicalAndLegacyOnlySessions_WithoutDuplicateHits` 变红，命中数 2 → 3）
  - 逐字节复原（SHA-256 `D72937E7A1A132975110C971A4CF5D7861BF0AF7EC5D27F7E769B20E1863041D` 一致）+ `-t:Rebuild` → **24/24 通过**。
- **未验证**：尚未重启并部署到运行中的 Core 进程做线上运行时 smoke（需由外部部署流程/重启后验收）。

## 影响与回滚

- **数据影响**：只读 `ChatMessages`，物化缓存落在 `<DataRoot>/fulltext-index/canonical-session-corpus/`，属可删可重建的索引目录，不改数据库 schema，也不改动私有 `logs/messages/`。
- **回滚**：`git revert` 本提交并按需删除 `<DataRoot>/fulltext-index/canonical-session-corpus/` 即可恢复旧行为；需重新构建并重启 Core 生效。

## 关联

- 诊断报告：[Docs/14_reports/2026-11-27-会话转录身份丢失与FTS语料缺失.md](../../../14_reports/2026-11-27-会话转录身份丢失与FTS语料缺失.md)
- 前序修复提交：`2e502a8`、`2f4adda`
