# PuddingGrep 代码地图

[上级索引](../code_map.md) · [工程](PuddingGrep.csproj) · [独立测试](../../Tests/Pudding.Retrieval.Tests/PuddingGrep/)

L1 逐行匹配内核，仅依赖 BCL。调用方负责文件枚举、目录排除、扫描预算和结果投影。

## 入口与语义

- [GrepMatcher](GrepMatcher.cs) 的 ForLiteral、ForRegex 每次扫描只准备一次。TryMatch 区分命中、未命中与超时，支持取消。零宽正则命中不要求有非空区间。
- [GrepPattern](GrepPattern.cs) 保存字面量或正则、大小写选项与校验错误。静态 IsMatch、FindAll 和 Match 沿用单行查询接口。
- [GrepSpan](GrepSpan.cs) 与 [GrepLineMatch](GrepLineMatch.cs) 表达非空、不重叠的区间和三态结果。
- 字面量使用 Ordinal 或 OrdinalIgnoreCase。正则使用 CultureInvariant，超时和非回溯策略由调用方指定。

## 调用边界

- [SearchGrepTool](../PuddingRuntime/Tools/BuiltIns/Search/SearchGrepTool.cs) 通过 [RetrievalMatcher](../PuddingRuntime/Tools/BuiltIns/Search/RetrievalMatcher.cs) 校验检索参数，按同一条件复核候选与扫描行。超时会影响覆盖结论。
- [NodeGrep](../PuddingNode.Agent/NodeGrep.cs) 只接受非回溯正则，每次匹配上限 250 毫秒，超时中止扫描。
