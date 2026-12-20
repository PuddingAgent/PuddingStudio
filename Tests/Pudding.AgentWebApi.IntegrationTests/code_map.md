# Pudding.AgentWebApi.IntegrationTests

[上级地图](../code_map.md) · [测试工程](Pudding.AgentWebApi.IntegrationTests.csproj) · [并行设置](AssemblyTestSettings.cs)

Web API 与 Agent 宿主集成测试共用串行测试进程。

| 组件 | 运行筛选条件 |
|---|---|
| [PuddingWebApi](PuddingWebApi/) | `TestCategory=Component.PuddingWebApi` |
| [PuddingAgent](PuddingAgent/) | `TestCategory=Component.PuddingAgent` |

测试引用 `PuddingAgent`，建议用 `--artifacts-path` 隔离构建和测试输出。测试进程按程序集串行。
