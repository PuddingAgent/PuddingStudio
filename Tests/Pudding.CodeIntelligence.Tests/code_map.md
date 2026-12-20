# Pudding.CodeIntelligence.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.CodeIntelligence.Tests.csproj) · [并行设置](AssemblyTestSettings.cs)

代码智能与检索探针单独运行，隔离 Roslyn 和 MSBuild 注册。

| 组件 | 运行筛选条件 |
|---|---|
| [PuddingCodeIntelligence](PuddingCodeIntelligence/) | `TestCategory=Component.PuddingCodeIntelligence` |
| [PuddingRetrievalEvalProbe](PuddingRetrievalEvalProbe/) | `TestCategory=Component.PuddingRetrievalEvalProbe` |

运行真实 TypeScript 提取用例时，需在 `Source/PuddingCodeIndexer.Cli/Scripts/node_modules` 中备好 TypeScript。边界检查分别验证生产闭包和进程依赖。
