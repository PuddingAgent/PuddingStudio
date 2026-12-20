---
title: 隔离提交钩子向测试传递的 Git 时间
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "避免外层提交时间覆盖快照测试在临时仓库新建的提交时间。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-staged-selection.md]
related_files: [TestScripts/check-staged-tests.ps1, Source/PuddingCoreTests/Core/GitSnapshotServiceTests.cs]
slug: changelog-test-consolidation-git-dates-2026-12-20
draft: false
---

# 隔离提交钩子向测试传递的 Git 时间

Phase 3 的 G5 首次提交在旧 Core 中触发 `ListSnapshots_ReturnsMostRecentFirst`。临时仓库的两次提交继承同一作者时间，`git log %aI` 返回相同值。在同一测试二进制上，传入固定 `GIT_AUTHOR_DATE` 时失败，移除后通过，各运行一条。

`TestScripts/check-staged-tests.ps1` 完成选测后，在已有 Git 环境隔离中一并清除作者和提交者时间，只影响钩子及其测试子进程。原测试、提交本身、选测与失败清单均不变。
