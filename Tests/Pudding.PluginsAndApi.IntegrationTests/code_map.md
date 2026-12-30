# Pudding.PluginsAndApi.IntegrationTests

[上级地图](../code_map.md) · [测试工程](Pudding.PluginsAndApi.IntegrationTests.csproj) · [并行设置](AssemblyTestSettings.cs)

插件宿主、Worker 与 HTTP API 共用串行集成测试及头像配置。

| 组件 | 运行筛选条件 |
|---|---|
| [代码工具与真实解析器](CodeTools/) | `FullyQualifiedName~PuddingRuntimeTests.Tools` |
| [PuddingToolPlugins.Host](PuddingToolPlugins.Host/) | `TestCategory=Component.PuddingToolPlugins.Host` |
| [PuddingToolPlugins](PuddingToolPlugins/) | `TestCategory=Component.PuddingToolPlugins` |
| [PuddingAgentConfiguration](PuddingAgentConfiguration/) | `TestCategory=Component.PuddingAgentConfiguration` |
| [PuddingAgentWork](PuddingAgentWork/) | `TestCategory=Component.PuddingAgentWork` |
| [PuddingModelEvaluation](PuddingModelEvaluation/) | `TestCategory=Component.PuddingModelEvaluation` |
| [PuddingOperatorApi](PuddingOperatorApi/) | `TestCategory=Component.PuddingOperatorApi` |
| [PuddingPluginAgentApi](PuddingPluginAgentApi/) | `TestCategory=Component.PuddingPluginAgentApi` |

完整集成复测需设置 `PUDDING_PLUGIN_TEST_ROOT` 为隔离目录，`PUDDING_PLUGIN_WORKER` 为本次构建的 Worker 可执行文件，`PUDDING_PLUGIN_FIXTURE` 为 `Sample.PluginFixture.dll`。测试进程按程序集串行。
