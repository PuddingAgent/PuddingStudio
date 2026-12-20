# Pudding.Core.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.Core.Tests.csproj) · [并行设置](AssemblyTestSettings.cs)

Core 与上下文剪枝共用分词夹具，检查生产依赖和进程中的宿主隔离。

| 组件 | 运行筛选条件 |
|---|---|
| [PuddingCore](PuddingCore/) | `TestCategory=Component.PuddingCore` |
| [PuddingContextPruning](PuddingContextPruning/) | `TestCategory=Component.PuddingContextPruning` |

通过 `../Fixtures/Tokenization/` 引用 Unicode 样本。组件依赖检查使用 `Pudding.TestCommon`，禁止引入 Runtime、Platform、宿主和编译器。
