# Pudding.Components.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.Components.Tests.csproj)

领域、基础库和跨平台工具的 MSTest 单元测试按组件隔离依赖检查。
用 `--filter "TestCategory!=Live"` 运行离线套件，或用 `--filter "TestCategory=Component.PuddingContextPolicy&TestCategory!=Live"` 按组件运行。

[并行策略与进程边界](AssemblyTestSettings.cs) 负责整组的依赖限制。各组件使用 [生产闭包检查器](../Pudding.TestCommon/ProductionBoundaryVerifier.cs) 核对自身引用。

## 领域与治理

- [PuddingAgentConfiguration](PuddingAgentConfiguration/)
- [PuddingAgentDelegation](PuddingAgentDelegation/)
- [PuddingAgentHub](PuddingAgentHub/)
- [PuddingAgentRuntimeBridge](PuddingAgentRuntimeBridge/)
- [PuddingAgents](PuddingAgents/)
- [PuddingAgentWork](PuddingAgentWork/)
- [PuddingAuthentication](PuddingAuthentication/)
- [PuddingAuthorization](PuddingAuthorization/)
- [PuddingCapabilityCatalog](PuddingCapabilityCatalog/)
- [PuddingContext](PuddingContext/)
- [PuddingContextHandoff](PuddingContextHandoff/)
- [PuddingContextPolicy](PuddingContextPolicy/)
- [PuddingConversationReadModel](PuddingConversationReadModel/)
- [PuddingDeliverables](PuddingDeliverables/)
- [PuddingGit](PuddingGit/)
- [PuddingMechanicalGates](PuddingMechanicalGates/)
- [PuddingEventing](PuddingEventing/)
- [PuddingExecutionResources](PuddingExecutionResources/)
- [PuddingGoalPolicy](PuddingGoalPolicy/)
- [PuddingHubShim](PuddingHubShim/)
- [PuddingInvocationPipeline](PuddingInvocationPipeline/)
- [PuddingMcp](PuddingMcp/)
- [PuddingModelEvaluation](PuddingModelEvaluation/)
- [PuddingModels](PuddingModels/)
- [PuddingOperatorAccess](PuddingOperatorAccess/)
- [PuddingPipelineDsl](PuddingPipelineDsl/)
- [PuddingPipelinePolicy](PuddingPipelinePolicy/)
- [PuddingPipelineRouting](PuddingPipelineRouting/)
- [PuddingReviews](PuddingReviews/)
- [PuddingScheduling](PuddingScheduling/)
- [PuddingToolGuidance](PuddingToolGuidance/)
- [PuddingTools](PuddingTools/)
- [PuddingWorkspace](PuddingWorkspace/)
- [PuddingWorkspaceIsolation](PuddingWorkspaceIsolation/)

## 基础库与 Harness

- [PuddingCliQuota](PuddingCliQuota/)
- [PuddingCliRuntime](PuddingCliRuntime/)
- [PuddingCrypto](PuddingCrypto/)
- [PuddingDiagnostics](PuddingDiagnostics/)
- [PuddingHarnessAudit](PuddingHarnessAudit/)
- [PuddingLlmUsage](PuddingLlmUsage/)
- [PuddingLlmUsageStorage](PuddingLlmUsageStorage/)
- [PuddingRealtimeAgent](PuddingRealtimeAgent/)
- [PuddingSecretReferences](PuddingSecretReferences/)
- [PuddingTokenization](PuddingTokenization/)
- [HarnessAgent.Core](HarnessAgent.Core/)

## 渠道与工具

- [PuddingCodexService](PuddingCodexService/)
- [PuddingDeepSeekWeb](PuddingDeepSeekWeb/)
- [PuddingDingTalk](PuddingDingTalk/)
- [PuddingFinance](PuddingFinance/)
- [PuddingHomeAssistant](PuddingHomeAssistant/)
- [PuddingHtml](PuddingHtml/)
- [PuddingLinuxTools](PuddingLinuxTools/)
- [Pudding.Ptc](Pudding.Ptc/)
- [PuddingSlack](PuddingSlack/)
- [PuddingSpeech](PuddingSpeech/)
- [PuddingSsh](PuddingSsh/)

## 浏览器与计算机自动化

- [PuddingBrowser.Authorization](PuddingBrowser.Authorization/)
- [PuddingBrowser.Automation](PuddingBrowser.Automation/)
- [PuddingComputer.Automation](PuddingComputer.Automation/)
- [PuddingComputer.Benchmark](PuddingComputer.Benchmark/)
- [PuddingComputer.Connection](PuddingComputer.Connection/)
