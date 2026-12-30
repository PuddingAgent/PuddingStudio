# Pudding.Retrieval.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.Retrieval.Tests.csproj)

索引、路径过滤、检索实现和评估共用一个跨平台 MSTest 套件。 使用 `--filter "TestCategory=Component.PuddingCodeIndex"` 按组件运行。

[并行策略及进程边界](AssemblyTestSettings.cs) 在初始化和结束时检查上层依赖、Roslyn 和 MSBuild。组件边界类通过 [ProductionBoundaryVerifier](../Pudding.TestCommon/ProductionBoundaryVerifier.cs) 检查生产项目和运行时闭包。路径规则的 [Git 对照样本](PuddingPathFiltering/Fixtures/) 随组件复制。

## 组件目录

- [PuddingCodeIndex](PuddingCodeIndex/)
- [PuddingFullTextIndex](PuddingFullTextIndex/)
- [PuddingFullTextIndex.Cli](PuddingFullTextIndex.Cli/)
- [PuddingVectorIndex](PuddingVectorIndex/)
- [PuddingIndexChunking](PuddingIndexChunking/)
- [PuddingPathFiltering](PuddingPathFiltering/)
- [PuddingGrep](PuddingGrep/)
- [PuddingTools.TextPatch](PuddingTools.TextPatch/)
- [PuddingMemoryGraph](PuddingMemoryGraph/)
- [PuddingDomain.Contracts](PuddingDomain.Contracts/)
- [PuddingRetrieval.Contracts](PuddingRetrieval.Contracts/)
- [PuddingRetrieval](PuddingRetrieval/)
- [PuddingRetrieval.Adapters](PuddingRetrieval.Adapters/)
- [PuddingRetrievalEval](PuddingRetrievalEval/)
