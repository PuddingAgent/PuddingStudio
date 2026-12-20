---
title: 测试工程合并 Phase 4 解决方案治理
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "分离主解与手工探针，登记遗漏的产品、示例、夹具和工具。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [PuddingAgentNetwork.slnx, PuddingProbes.slnx, Samples/ToolPlugins/TextTools/TextTools.csproj]
slug: changelog-test-consolidation-p4-solutions-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 解决方案治理

- `dotnet sln … list` 读取 [主解](../../../../PuddingAgentNetwork.slnx) 170 项与[探针解](../../../../PuddingProbes.slnx) 8 项。生产 137 项含 GM，测试 14 项，夹具 5 项，示例 10 项，工具 4 项。按磁盘路径逐一归类，排除 MiniProject 夹具输入。方案中生产预估 138 项没有扣除转入工具组的 MemoryEngineBenchmarks。
- 删除无源文件、无引用的 Source/PuddingGit.Tools 及孤立的 Source/_search_prompts.ps1，同步 Source/code_map.md。TextTools 在主解内可直接引用同版 SDK 与 Contracts。独立构建仍要求发布 SDK。隔离重编生成 Sample.TextTools.dll，PipelineRouting 命中已知边界错误。完整构建与门禁结果见后续终验。
