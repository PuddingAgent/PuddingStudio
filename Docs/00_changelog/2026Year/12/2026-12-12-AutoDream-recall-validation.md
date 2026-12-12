---
title: 记忆图书馆与智能体召回部署核验
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "记忆图书馆与智能体召回部署核验"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Docs/12_features/memory-design/impl-auto-dream.md, Source/PuddingMemoryEngine/code_map.md]
slug: changelog-auto-dream-recall-validation
draft: false
---

# 记忆图书馆与智能体召回部署核验

- [AutoDream 机制](../../../12_features/memory-design/impl-auto-dream.md)补充自动编目、核实原文、统一星标和主智能体隔离规则，`Source/PuddingMemoryEngine/code_map.md` 增加编目与重要记忆的服务入口。
- Guardian 已将 Core 部署至本机并报告健康。使用该进程安装目录内的记忆引擎、运行时和核心程序集读取约 1.15 GB 的在线备份副本。按编号与原题检索 29 页，均成功。自动召回按题和编号均为 29 页排首位。所属智能体读取正文 29 页，另一智能体按编号搜索、按原题自动召回、直接读取私有正文均为 0。截取每个标题前 10 个字符，自动召回有 28 页排首位，29 页都在前五条中。
- 浏览器核对目录、星标、来源抽屉、整理步骤和聊天状态。部署后本地接口复核目标馆可见笔记 47 页，其中星标 10 页。编目 5 批共 15 步，1,088 条原文保留在历史素材中，提取出 4 个主题、5 卷共 29 页，所有编号唯一并有来源。来源和指针接口均返回 200。
- 限制包括仅验证目标馆的已知标题、截断标题和编号，未逐条人工核实历史素材或通过外部模型验收自由提问。早期浏览器检查时为 v6.45.0+dirty，最终 Core 保留本机已部署的 v6.46.0 前端。对照隔离构建核实运行目录中的核心、记忆引擎、运行时、平台、宿主和前端入口文件哈希一致。
- 隔离和排序两次提交门禁均判定无新增失败。排序门禁执行记忆 75 项、平台 17 项、运行时 222 项。已知的上下文压缩测试 `ContextPipeline_ShouldTriggerGentleCompaction` 仍失败。宿主未匹配筛选条件后额外运行全套，460 项通过，登录配置测试 `BootstrappedSecurityJson_IsTheJwtConfigurationSource` 失败。插件宿主 6 项因环境限制未执行。本次没有改动上述配置或测试。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
