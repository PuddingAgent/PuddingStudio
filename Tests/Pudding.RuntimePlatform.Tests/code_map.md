# Pudding.RuntimePlatform.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.RuntimePlatform.Tests.csproj) · [并行设置](AssemblyTestSettings.cs)

Runtime、Platform、记忆引擎与配置迁移共用离线测试入口。涉及进程状态的类串行执行。

| 组件 | 运行筛选条件 |
|---|---|
| [PuddingRuntime](PuddingRuntime/) | `TestCategory=Component.PuddingRuntime` |
| [PuddingPlatform](PuddingPlatform/) | `TestCategory=Component.PuddingPlatform` |
| [PuddingMemoryEngine](PuddingMemoryEngine/) | `TestCategory=Component.PuddingMemoryEngine` |
| [PuddingConfigTransfer](PuddingConfigTransfer/) | `TestCategory=Component.PuddingConfigTransfer` |

离线运行请使用 `--filter "TestCategory!=Live"`。Platform 的本地 stdio 探针使用 `Tests/Mcp.Cli/bin/<Configuration>/net10.0` 下的产物，默认构建会通过项目引用生成它。共享状态包含 SQLite 连接池、头像文件、环境变量及目标续跑注册表。
