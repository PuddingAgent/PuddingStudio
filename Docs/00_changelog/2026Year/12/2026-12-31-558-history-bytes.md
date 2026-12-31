---
title: 长历史压缩率统计复用 UTF-8 缓冲区
author: hyfree
date: 2026-12-31
last_reviewed: 2026-12-31
status: archived
description: "任务 #558，长历史压缩率统计复用 UTF-8 缓冲区。"
categories: [docs, changelog]
tags: [memory, performance]
related_docs: [Docs/12_features/PuddingAgent内存减半改造方案-2026-12-31.md]
related_files: [Source/PuddingCore/Platform/LlmOptions.cs, Source/PuddingCore/Platform/EntropyProbe.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ToolExposureBudgetTests.cs, TestScripts/test-llm-tool-measurement.cs, TestScripts/code_map.md]
slug: changelog-2026-12-31-558-history-bytes
draft: false
---

# 长历史压缩率统计复用 UTF-8 缓冲区

2026-12-31，任务 #558，分支 `perf/558-memory`。参见[内存减半改造方案](../../../12_features/PuddingAgent内存减半改造方案-2026-12-31.md)。

原统计会拼接整段历史并复制 UTF-8 数组。现在只收集行引用，按准确字节数租用缓冲区，一次写入 gzip 后清零归还。多次写入会改变压缩长度，已用跨边界中文和表情测试排除该做法。

dotnet test Tests/Pudding.RuntimePlatform.Tests 定向工具、预算、暖前缀和窗口用例 228/228。将同一 test-llm-tool-measurement.cs 放到 f7bb19a 和候选的 TestScripts，分别用 dotnet run --file TestScripts/test-llm-tool-measurement.cs 交错运行三组。每组 239 条消息、104 个工具、预热 3 次后测量 20 次。原版三组进程累计托管分配 136 MB 左右（135650288、135633608、135643256 B），候选三组均 2555648 B。工具定义 174611 B，估算 261630 Token 和工具哈希一致。该结果包含单回合工具测量复用，不代表实际对话、索引交错时的专用工作集。

涉及文件

- `Source/PuddingCore/Platform/LlmOptions.cs`
- `Source/PuddingCore/Platform/EntropyProbe.cs`
- `Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/ToolExposureBudgetTests.cs`
- `TestScripts/test-llm-tool-measurement.cs`
- `TestScripts/code_map.md`
