---
title: 2026-12-24 DirectLlm 韧性增强（分层响应头超时、指数退避抖动与统一熔断）
author: hyfree
date: 2026-12-24
last_reviewed: 2026-12-30
status: archived
description: "为 DirectLlmClient 补齐分层 HTTP 响应头超时、指数退避+抖动、流式与非流式统一熔断，以及可开关的连接池传输配置。"
categories: [docs, changelog]
tags: [llm, resilience, timeout, circuit-breaker, deepseek]
related_docs: []
related_files: [Source/PuddingRuntime/Services/DirectLlmClient.cs, Source/PuddingRuntime/Services/DirectLlmTransportOptions.cs, Source/PuddingCore/Abstractions/ILlmConfigService.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Connectors.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/DirectLlmResilienceTests.cs]
slug: changelog-2026-12-24-directllm-resilience
draft: false
---

# 2026-12-24 DirectLlm 韧性增强（分层响应头超时、指数退避抖动与统一熔断）

- **配置向后兼容**：在 [ILlmConfigService.cs](../../../../Source/PuddingCore/Abstractions/ILlmConfigService.cs)、[PuddingConfigModels.cs](../../../../Source/PuddingCore/Configuration/PuddingConfigModels.cs)、[PuddingFileLlmConfigService.cs](../../../../Source/PuddingCore/Configuration/PuddingFileLlmConfigService.cs) 与 [JsonLlmConfigService.cs](../../../../Source/PuddingCore/Abstractions/JsonLlmConfigService.cs) 新增可选策略字段 `ResponseHeadersTimeoutSeconds`（默认 `30`s）与 `MaxRetryDelaySeconds`（默认 `16`s）。
- **分层响应头超时**：在 [LlmCallDiagnosticsScope.cs](../../../../Source/PuddingCore/Observability/LlmCallDiagnosticsScope.cs) 增加 `OnDispatch`/`OnHeadersReceived` 回调，并在 [OpenAiLlmGateway.cs](../../../../Source/PuddingGateway/Llm/OpenAiLlmGateway.cs)、[ResponsesLlmGateway.cs](../../../../Source/PuddingGateway/Llm/ResponsesLlmGateway.cs)、[AnthropicMessagesLlmGateway.cs](../../../../Source/PuddingGateway/Llm/AnthropicMessagesLlmGateway.cs) 的非流式路径统一使用 `HttpCompletionOption.ResponseHeadersRead` 与 `MarkDispatch`/`MarkHeaders`。在 [DirectLlmClient.cs](../../../../Source/PuddingRuntime/Services/DirectLlmClient.cs) 中，每次尝试单独配置响应头超时守卫：收到响应头即解除，未收到则快速中止并进入重试；保留首块超时与流空闲看门狗分层语义。
- **指数退避 + Equal Jitter**：在 [DirectLlmClient.cs](../../../../Source/PuddingRuntime/Services/DirectLlmClient.cs) 的流式与非流式重试路径统一改为指数退避（受 `MaxRetryDelaySeconds` 封顶）加 `[0.5x, 1.0x]` 抖动；保持 `modelRetry.ts` canonical 摘要格式与 DeepSeek HTTP/1.1↔HTTP/2 预头重置协商行为不变。
- **统一熔断（Buffered + Streaming）**：流式 `ChatStreamAsync` 与非流式 `ChatAsync` 共享同一 provider 熔断状态机（支持 HalfOpen 单探针防并发惊群、外部取消安全释放探针、4xx 不触发熔断），拒绝时统一附着 `DiagnosticCauseCode.CircuitOpen` 因果结论并记录活动错误码。
- **可开关连接池配置**：新增 [DirectLlmTransportOptions.cs](../../../../Source/PuddingRuntime/Services/DirectLlmTransportOptions.cs)（绑定配置节 `DirectLlm:Transport`，`EnablePoolTuning` 默认 `true`，`UseProxy` 默认 `true` 保留系统代理）并接入 [PuddingServiceCollectionExtensions.Connectors.cs](../../../../Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Connectors.cs)。
- **验证状态**：
  - `dotnet build Source/PuddingHost/PuddingHost.csproj --nologo`：0 错误。
  - `dotnet test Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj --nologo --filter "FullyQualifiedName~DirectLlmResilienceTests|FullyQualifiedName~LlmStreamObservabilityTests"`：46/46 通过（含新增 [DirectLlmResilienceTests.cs](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/DirectLlmResilienceTests.cs) 11 项及既有 `LlmStreamObservabilityTests` 35 项）。
  - `dotnet test Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~LlmGateway|FullyQualifiedName~LlmConfig|FullyQualifiedName~DirectLlm|FullyQualifiedName~LlmStream|FullyQualifiedName~Diagnostic"`：217/217 通过。
- **未完成 / 留待后续**：未执行真实外网 DeepSeek 端到端冒烟与外置部署重启验收；连接池调优效果需在真实代理环境下观察长期运行遥测。
