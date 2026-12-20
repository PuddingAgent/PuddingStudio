# Tests 代码地图

> 上级索引：[根索引](../code_map.md) · 全仓测试工程编译门禁：`cmd /c Tools\Dev\build-all-tests.cmd`。
> 约定：双轨期保留原组件单元测试入口 `Source/<组件>Tests/`（与组件同级）；本目录存放合并单元测试、跨层集成测试、端到端套件、协议探针与夹具。

共享设施 · [Pudding.TestCommon](Pudding.TestCommon/) 提供仓库定位、异步等待和生产依赖闭包检查。[Tokenization](Fixtures/Tokenization/) 保存分词与 Core 共用的 Unicode 回归样本。

## 1. 核心集成与宿主测试

| 目录 | 覆盖范围 | 入口 |
|------|----------|------|
| `PuddingDesktop.Tests/` | Desktop 进程监督、配置与调试反向代理 | [code_map](PuddingDesktop.Tests/code_map.md) |
| `PuddingDesktop.GuardianIntegrationTests/` | Guardian 真实 WinUI 控制面集成门禁 | [code_map](PuddingDesktop.GuardianIntegrationTests/code_map.md) |
| `PuddingDesktop.Diagnostics.Tests/` | 桌面启动/退出现场记录与补录 | [code_map](PuddingDesktop.Diagnostics.Tests/code_map.md) |
| `PuddingHost.Tests/` | Core 组合根、Browser Bridge 端点与控制面 | [code_map](PuddingHost.Tests/code_map.md) |
| `PuddingAgent.IntegrationTests/` | Agent 端到端宿主集成测试 | [code_map](PuddingAgent.IntegrationTests/code_map.md) |
| `e2e/` | 端到端集成验收脚本 | [目录](e2e/) |

## 2. 公共 API 与插件集成测试

| 目录 | 覆盖范围 | 入口 |
|------|----------|------|
| `PuddingAgentConfiguration.IntegrationTests/` | 配置 API manifest/HTTP 集成验收 | [code_map](PuddingAgentConfiguration.IntegrationTests/code_map.md) |
| `PuddingAgentWork.IntegrationTests/` | 单轮执行 SQLite/HTTP 因果回执验收 | [code_map](PuddingAgentWork.IntegrationTests/code_map.md) |
| `PuddingOperatorApi.IntegrationTests/` | 算子 API 到原技能评分器集成验收 | [code_map](PuddingOperatorApi.IntegrationTests/code_map.md) |
| `PuddingModelEvaluation.IntegrationTests/` | 模型评估真实 Worker 与回归验收 | [code_map](PuddingModelEvaluation.IntegrationTests/code_map.md) |
| `PuddingPluginAgentApi.IntegrationTests/` | 插件 Agent API 端到端验收 | [code_map](PuddingPluginAgentApi.IntegrationTests/code_map.md) |
| `PuddingToolPlugins.*` | [Fixture](PuddingToolPlugins.Fixture/code_map.md)（故障夹具）· [HostTests](PuddingToolPlugins.HostTests/code_map.md) · [IntegrationTests](PuddingToolPlugins.IntegrationTests/code_map.md) | 各目录 `code_map.md` |

## 3. 浏览器、数据库与 CLI 探针

| 目录 | 覆盖范围 | 入口 |
|------|----------|------|
| `PuddingBrowser.AgentTools.Tests/` | `browser_*` 工具契约与行为测试 | [code_map](PuddingBrowser.AgentTools.Tests/code_map.md) |
| `PuddingBrowser.TestSite/` · `WebView2.Smoke/` | 最小观察测试站点与真实 WPF 消息泵冒烟 | [TestSite](PuddingBrowser.TestSite/code_map.md) · [Smoke](PuddingBrowser.WebView2.Smoke/code_map.md) |
| `PuddingRecovery.SchemaProbe/` | SQLite 数据库快照只读兼容校验器 | [code_map](PuddingRecovery.SchemaProbe/code_map.md) |
| `HarnessAgent.*` · `Mcp.Cli/` | Harness 核心测试、分层冒烟 CLI 与 MCP 探针 | [Core.Tests](HarnessAgent.Core.Tests/code_map.md) · [Harness.Cli](HarnessAgent.Cli/code_map.md) · [Mcp.Cli](Mcp.Cli/code_map.md) |

## 4. SDK、插件与示例客户端回归测试

[Pudding.SdkAndPlugins.Tests](Pudding.SdkAndPlugins.Tests/code_map.md) 将 SDK、插件单元测试和离线示例合在同一套件，迁移期保留原工程。

与 [`Samples/`](../Samples/code_map.md) 一一对应的离线假 API 测试：
[AgentConfigurationClient](AgentConfigurationClient.Tests/code_map.md) · [AgentDirectoryClient](AgentDirectoryClient.Tests/code_map.md) · [AgentModelPolicyClient](AgentModelPolicyClient.Tests/code_map.md) · [AgentWorkClient](AgentWorkClient.Tests/code_map.md) · [CapabilityCatalogClient](CapabilityCatalogClient.Tests/code_map.md) · [ExecutionBudgetClient](ExecutionBudgetClient.Tests/code_map.md) · [GoalDecisionPresenter](GoalDecisionPresenter.Tests/code_map.md) · [ModelEvaluationClient](ModelEvaluationClient.Tests/code_map.md) · [ReviewAuditPlugin](ReviewAuditPlugin.Tests/code_map.md)

## 5. 双轨单元测试

- [Pudding.Retrieval.Tests](Pudding.Retrieval.Tests/code_map.md) 索引、路径过滤、检索实现和评估共用一个跨平台 MSTest 套件。
- [Pudding.Components.Tests](Pudding.Components.Tests/code_map.md) 领域、基础库和跨平台工具的 MSTest 单元测试按组件隔离依赖检查。
- [Pudding.CapabilityAndDesktopCore.Tests](Pudding.CapabilityAndDesktopCore.Tests/code_map.md) 能力通道、Browser.AgentTools 与无 UI 桌面组件共用一个跨平台 xUnit 套件。
- [Pudding.Core.Tests](Pudding.Core.Tests/code_map.md) Core 与上下文剪枝共用分词夹具，检查生产依赖和进程中的宿主隔离。
- [Pudding.RuntimePlatform.Tests](Pudding.RuntimePlatform.Tests/code_map.md) Runtime、Platform、记忆引擎与配置迁移共用离线测试入口。涉及进程状态的类串行执行。
- [Pudding.CodeIntelligence.Tests](Pudding.CodeIntelligence.Tests/code_map.md) 代码智能与检索探针单独运行，隔离 Roslyn 和 MSBuild 注册。
- [Pudding.Computer.Windows.Tests](Pudding.Computer.Windows.Tests/code_map.md) Windows、UI 自动化、Worker 和基准运行器共用 Windows WPF 测试工程。
- [Pudding.AgentWebApi.IntegrationTests](Pudding.AgentWebApi.IntegrationTests/code_map.md) Web API 与 Agent 宿主集成测试共用串行测试进程。
- [Pudding.PluginsAndApi.IntegrationTests](Pudding.PluginsAndApi.IntegrationTests/code_map.md) 插件宿主、Worker 与 HTTP API 共用串行集成测试及头像配置。

## 6. 原单元测试工程（位于 `Source/`）

- 核心主干：[PuddingCoreTests](../Source/PuddingCoreTests/code_map.md) · [PuddingRuntimeTests](../Source/PuddingRuntimeTests/code_map.md) · [PuddingPlatformTests](../Source/PuddingPlatformTests/code_map.md) · [PuddingWebApiTests](../Source/PuddingWebApiTests/code_map.md) · [PuddingMemoryEngineTests](../Source/PuddingMemoryEngineTests/code_map.md)
- 专项组件：其余独立组件测试均遵循 `../Source/<组件>Tests/` 命名约定，并在各自目录维护轻量索引。
