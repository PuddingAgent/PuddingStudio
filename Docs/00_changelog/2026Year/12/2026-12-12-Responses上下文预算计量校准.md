---
title: 2026-12-12 Responses 上下文预算计量校准
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-30
status: archived
description: "让工具定义和历史续传按 Responses 实际发送格式计量，复核冷启动、自动压缩和下一回合。"
categories: [docs, changelog]
tags: [context, deepseek, responses, compaction]
related_docs: [Docs/07_architecture/前缀缓存友好的会话压缩.md]
related_files: [Source/PuddingGateway/Llm/ResponsesLlmGateway.cs, Source/PuddingCore/Models/ResponsesPayload.cs, Source/PuddingCore/Platform/LlmOptions.cs, Source/PuddingCoreTests/ResponsesLlmGatewayTests.cs, Source/PuddingCoreTests/Platform/ExactTokenizerRequestMeasurementTests.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Compaction.cs, Source/PuddingRuntime/Services/AgentLoop/ModelCostFeedback.cs, Source/PuddingRuntime/Services/DirectLlmClient.cs, Source/PuddingRuntime/Services/LlmRequestBudgetGuard.cs, Source/PuddingRuntime/Services/LlmRequestTextBudget.cs, Source/PuddingRuntime/Services/WarmPrefixCompaction.cs, Source/PuddingRuntimeTests/Services/LlmRequestBudgetGuardTests.cs, Source/PuddingRuntimeTests/Services/LlmRequestTextBudgetTests.cs]
slug: changelog-2026-12-12-responses-budget-measurement
draft: false
---

# 2026-12-12 Responses 上下文预算计量校准

## 变更

- [ResponsesPayload](../../../../Source/PuddingCore/Models/ResponsesPayload.cs) 和 [网关](../../../../Source/PuddingGateway/Llm/ResponsesLlmGateway.cs) 共用工具结构和 Unicode 编码，流式与普通回复的续传项均按实际回放编码保存。
- [ContextUsageSnapshotStore](../../../../Source/PuddingCore/Platform/LlmOptions.cs) 对同一工具列表只序列化一次，保留工具指纹。用 0～128 个工具的对照请求估计 DeepSeek V4.1 Flash 模板开销。只有启用对应精确词表、走 Responses 且带工具时才计入，按约 208 tokens 加每个函数及顶层参数各 4 tokens 计算。此为实测近似，可能随服务商变化。
- [请求预算](../../../../Source/PuddingRuntime/Services/LlmRequestBudgetGuard.cs) 与 [压缩计划](../../../../Source/PuddingRuntime/Services/WarmPrefixCompaction.cs) 传递模型协议，覆盖准备、追加、提交复测和重试。[文本预算](../../../../Source/PuddingRuntime/Services/LlmRequestTextBudget.cs) 对助手的 Responses 续传项只计一次。模型窗口、64,000 输出预留、1,024 缓冲和自动压缩阈值不变。

## 验证

在隔离测试程序中使用项目网关、精确词表、预算检查、分段摘要及压缩提交前校验。以 48 个内置工具的定义和合成中文对话调用 DeepSeek Flash，未执行工具。1,000,000 窗口下，预算 934,976。分段摘要共 26 次请求，覆盖 110 条消息，编号仅出现在被覆盖的最早用户消息，压缩后及下一回合均正确回答。表中已用均含缓存命中。

| 阶段 | 本地估算 | 服务商输入 | 按实测剩余 |
|---|---:|---:|---:|
| 冷启动 | 15,250 | 15,239 | 919,737 |
| 压缩前 | 651,508 | 636,599 | 298,377 |
| 压缩后首请求 | 445,760 | 435,777 | 499,199 |
| 下一用户回合 | 445,846 | 435,794 | 499,182 |

在独立冷启动对照中，固定输入、工具和路由，修复前后估算由 37,145 变为 15,244，服务商两次均回报 15,233。本次校正只影响预算估算。

- Windows 拒绝 VSTest 监听父进程，改用 MSTest 直接入口。PuddingCoreTests 全量 1,267 通过、1 个未配置词表用例跳过。清除本次子进程词表变量后定向 57 项通过，覆盖该用例。PuddingRuntimeTests 定向 32 项通过，覆盖冷启动预算、压缩前后复测、硬上限、工具回放、计量反馈及持久提交。
- [前缀缓存友好的会话压缩](../../../07_architecture/前缀缓存友好的会话压缩.md)。本次验证使用新编译组件及真实模型，未部署或重启现有 Desktop/Core，未修改现有用户会话。
