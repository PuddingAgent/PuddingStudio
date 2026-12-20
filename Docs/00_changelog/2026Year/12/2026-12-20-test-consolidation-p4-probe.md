---
title: 测试工程合并 Phase 4 修复 SSH 探针链接与能力探测
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "将白盒反例探针和工作树状态采集切换到 G1，适配流式 SFTP 与能力快照。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/ssh-probe/review-counterexamples/ReviewCounterexamples.csproj, Source/PuddingSsh/PuddingSsh.csproj, PuddingProbes.slnx]
slug: changelog-test-consolidation-p4-probe-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 修复 SSH 探针链接与能力探测

- `ReviewCounterexamples` 引用 G1 的三个 SshFakes 源文件。使用独立程序集名和显式内部可见性，不再借用已退役的测试程序集名。SSH 手工探针的源码状态采集跟随 G1。
- 用现有内存通道的排他创建与写入钩子模拟竞争、取消，能力等待场景走上传。下载被拒绝时允许输出文件不存在。
- `PuddingProbes.slnx` 八项构建成功，主解增量构建成功。G1 的 SSH 非 Live 用例 301/301 通过。仅本地运行反例程序，六项均未复现历史故障（该诊断工具只有六项全部复现才返回 0，本次返回 1）。未启动真实远端探针。
