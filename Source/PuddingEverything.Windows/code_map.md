# PuddingEverything.Windows

[上级索引](../code_map.md) · [工程](PuddingEverything.Windows.csproj)

[EverythingSdk](EverythingSdk.cs) 实现 [IEverythingSdk](../PuddingTools.Contracts/IEverythingSdk.cs)，负责 Windows x64 可用性探测、串行调用和 SDK 状态清理。工程将配套的原生库复制到宿主输出根目录。

[宿主](../PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs) 通过 `AddEverythingFileSearch` 选择此适配器。[文件搜索工具](../PuddingRuntime/Tools/BuiltIns/Files/FileSearchTool.cs) 保留目录范围复核、覆盖状态与递归回退策略。
