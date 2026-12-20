# Pudding.SdkAndPlugins.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.SdkAndPlugins.Tests.csproj) · [并行策略与进程边界](AssemblyTestSettings.cs)

本套件通过 MSTest 和 VSTest 离线运行。组件目录保留原测试命名空间。使用 `--filter "TestCategory=Component.Pudding.Api.Sdk"` 选择单个组件，或用 `--filter "TestCategory=Domain.Samples"` 选择领域。

| 领域 | 组件目录与筛选名 |
|---|---|
| `Sdk` | [Pudding.Api.Sdk](Pudding.Api.Sdk/) |
| `ToolPlugins` | [Pudding.ToolPlugins.AgentSdk](Pudding.ToolPlugins.AgentSdk/) · [Pudding.ToolPlugins.Runtime](Pudding.ToolPlugins.Runtime/) |
| `Samples` | [ReviewAudit](ReviewAudit/) · [AgentConfigurationClient](AgentConfigurationClient/) · [AgentDirectoryClient](AgentDirectoryClient/) · [AgentModelPolicyClient](AgentModelPolicyClient/) · [AgentWorkClient](AgentWorkClient/) |
| `Samples` | [CapabilityCatalogClient](CapabilityCatalogClient/) · [ExecutionBudgetClient](ExecutionBudgetClient/) · [GoalDecisionPresenter](GoalDecisionPresenter/) · [ModelEvaluationClient](ModelEvaluationClient/) |

单元测试不加载 Core、Runtime、Platform、Host、Agent 或 Desktop。需要真实 Worker 的插件集成测试仍在独立工程运行。
