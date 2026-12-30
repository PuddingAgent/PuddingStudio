# Tests 代码地图

[根索引](../code_map.md) · [组件化交付规程](../Docs/10_conventions/组件化交付规程.md) · [门禁说明](../TestScripts/README.md)

自动化测试统一在本目录。先按依赖和运行环境选套件，再按组件目录定位。MSTest 按 `TestCategory=Component.<组件名>` 过滤，xUnit 按 `Component=<组件名>` 过滤。离线运行 MSTest 时加 `TestCategory!=Live`。

## 主套件

| 入口 | 组件边界 |
|---|---|
| [本机 MCP 协作](PuddingMcpHub.Tests/code_map.md) | 独立 Hub 工具、等待与认证，复用 [S1 传输](PuddingMcpServer.Tests/code_map.md) |
| [G1 Components](Pudding.Components.Tests/code_map.md) | 领域策略、基础库、渠道、跨平台 Browser 与 Computer |
| [G2 Retrieval](Pudding.Retrieval.Tests/code_map.md) | 代码、全文与向量索引，检索与评估。隔离 Roslyn 和 MSBuild |
| [G3 SdkAndPlugins](Pudding.SdkAndPlugins.Tests/code_map.md) | SDK、插件单元测试和 [Samples](../Samples/code_map.md) 的离线客户端 |
| [G4 CapabilityAndDesktopCore](Pudding.CapabilityAndDesktopCore.Tests/code_map.md) | 能力协议、浏览器工具、无 UI 桌面组件，使用 xUnit |
| [G5 Core](Pudding.Core.Tests/code_map.md) | 内核、上下文剪枝与分词回归 |
| [Runtime API](PuddingRuntime.Api.Tests/) · [记忆核心](PuddingMemoryEngine.Core.Tests/) | 独立验证控制面路由、授权、转录身份和向量处理 |
| [G6 RuntimePlatform](Pudding.RuntimePlatform.Tests/code_map.md) | Runtime、Platform、记忆引擎与配置迁移，隔离进程级状态 |

## 独立运行环境

| 入口 | 隔离原因 |
|---|---|
| 节点执行契约与协议 | [执行端口](PuddingExecution.Contracts.Tests/) · [反向双向流](PuddingNode.Protocol.Tests/)，独立验证叶工程 |
| 节点信任与派发 | [令牌、证书与配对](PuddingNode.CA.Tests/) · [连接与回执](PuddingNode.Broker.Tests/) · [调度](PuddingNode.Scheduler.Tests/) · [控制面与反连回环](PuddingNode.Control.Tests/) |
| 工作区工具路由 | [执行位置、参数翻译与回执](PuddingTools.Routing.Tests/)，独立验证无宿主依赖 |
| 节点代理 | [执行、隔离与回环 gRPC](PuddingNode.Agent.Tests/)，独立工作节点与真实 Broker |
| [节点双端回环](PuddingNode.IntegrationTests/README.md) | 宿主管理 API、专用 HTTP/2 监听与独立 pudding-noded 进程，验证工作区工具、重连和吊销 |
| [E1 CodeIntelligence](Pudding.CodeIntelligence.Tests/code_map.md) | Roslyn 和 MSBuild 注册 |
| [E2 Computer.Windows](Pudding.Computer.Windows.Tests/code_map.md) | Windows 与 WPF、UI 自动化、Worker 和基准运行器 |
| [E3 Desktop](PuddingDesktop.Tests/code_map.md) | 桌面进程监督、配置、WebView2 与调试代理 |
| [E4 GuardianIntegration](PuddingDesktop.GuardianIntegrationTests/code_map.md) | WinUI 控制面与 Guardian 真实进程 |
| [E5 WebView2.Smoke](PuddingBrowser.WebView2.Smoke/code_map.md) | WPF 消息泵手动冒烟程序，只构建，不计入自动化测试 |
| [E6 Host](PuddingHost.Tests/code_map.md) | Core 组合根、Browser Bridge 和控制面 |
| [E7 AgentWebApi](Pudding.AgentWebApi.IntegrationTests/code_map.md) | 真实 Agent 宿主与 HTTP 端点，串行执行 |
| [E8 PluginsAndApi](Pudding.PluginsAndApi.IntegrationTests/code_map.md) | 插件 Worker、宿主和公共 API，需独立测试根和本次构建的夹具 |

Windows 和 Desktop 构建、测试、发布串行执行。全量编译用 [build-all-tests.cmd](../Tools/Dev/build-all-tests.cmd)。[check-dependent-suites.ps1](../TestScripts/check-dependent-suites.ps1) 沿生产项目引用查找受影响的组件。

## 共享设施与探针

- [归档实现](Fixtures/Archived/code_map.md) 由组件、检索套件做离线回归，生产项目不得引用。
- [Pudding.TestCommon](Pudding.TestCommon/) 提供仓库定位、等待、时钟和生产依赖闭包检查。[Tokenization](Fixtures/Tokenization/) 保存共用 Unicode 样本。
- 主解夹具包括 [插件](PuddingToolPlugins.Fixture/code_map.md)、[浏览器站点](PuddingBrowser.TestSite/code_map.md)、[恢复探针](PuddingRecovery.SchemaProbe/code_map.md) 和 [MCP CLI](Mcp.Cli/code_map.md)。
- [Harness CLI](HarnessAgent.Cli/code_map.md) 随 [PuddingProbes.slnx](../PuddingProbes.slnx) 维护。[e2e](e2e/) 存放端到端验收脚本。
