---
title: 2026-12-20 算子模型绑定与网关协议隔离
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "模型绑定时按冻结协议解析网关工厂，算子层不再列举供应商协议或构造具体网关。"
categories: [docs, changelog]
tags: [operators, llm, architecture]
related_docs: [Docs/12_features/S1a-判定算子基础设施-实施规格-2026-09-21.md, Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p4-final.md]
related_files: [Source/PuddingRuntime/Operators/PublicApi/ConfiguredExecutionModelBinder.cs, Source/PuddingRuntime/Services/Llm/TextLlmGatewayRegistry.cs, Tests/Pudding.PluginsAndApi.IntegrationTests/PuddingModelEvaluation/ConfiguredModelTests.cs, TestScripts/test-operators-architecture-gates.ps1, TestScripts/test-operator-api.ps1]
slug: changelog-2026-12-20-operators-arch-gate
draft: false
---

# 2026-12-20 算子模型绑定与网关协议隔离

任务 `c222e5bb312049cfabc622f26a4144c4`。[S1a 规格](../../../12_features/S1a-判定算子基础设施-实施规格-2026-09-21.md) §5.2 要求两个算子目录均与供应商隔离。基线 `07cbfa2` 的绑定器既列举协议又构造具体网关，命中 3 处。保留门禁规则和扫描范围，未加豁免。

- `Source/PuddingRuntime/Services/Llm/TextLlmGatewayRegistry.cs` 统一维护三种文本协议与工厂的映射。未知协议没有默认网关。
- `Source/PuddingRuntime/Operators/PublicApi/ConfiguredExecutionModelBinder.cs` 核对调用方快照和配置，在绑定时保存对应工厂。调用时仍先取得限流槽，再按请求创建客户端和网关。
- `Tests/Pudding.PluginsAndApi.IntegrationTests/PuddingModelEvaluation/ConfiguredModelTests.cs` 增加离线路由、兼容字段、协议大小写和快照不一致的回归用例，校验请求上限、响应内容与用量结算。

## 验证

- `TestScripts/test-operators-architecture-gates.ps1` 由退出 1 变为 0。Core 12 个文件、Runtime 13 个文件，供应商隔离与反向依赖均 0 命中。
- `TestScripts/test-operator-api.ps1` 的 5 组共 95/95 通过，0 跳过。
- 额外执行 `TestScripts/test-model-evaluation-api.ps1`。模型评估集成 15/15 通过，含绑定器 10 条。脚本在插件集成组失败，单独补跑其后续父任务预算组 20/20 通过。

## 遗留

[Phase 4 终验](2026-12-20-test-consolidation-p4-final.md) 已记录插件回放用例 `SdkSubmittedWork_ProducesVersionedArtifact_AndObserverArchive` 失败。本次修改和单独构建的 `07cbfa2` 均在 `FoundationPrototypeTests.cs` 第 180 行得到 `replay.Delivered = 3`，断言期望 1。本卡未改插件回放逻辑，未部署。
