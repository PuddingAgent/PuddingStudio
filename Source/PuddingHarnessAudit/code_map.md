# PuddingHarnessAudit 代码地图

只依赖 BCL 的回合遥测契约和离线分析库。文件读写和生命周期由消费方负责。

| 入口 | 职责 |
|---|---|
| [HarnessTurn.cs](HarnessTurn.cs) | 版本化 JSONL 契约与单行解析，轮次从 1 开始 |
| [HarnessAnalyzer.cs](HarnessAnalyzer.cs) | 按服务商、模型、版本分组分析与配对比较 |
| [工程文件](PuddingHarnessAudit.csproj) | 构建时拒绝包与项目引用 |

## 不变量

- 单个 Turn 只计一次。未上报的 token 与零命中分开处理。
- 本地耗时只相加互斥的组装、准备和同步压缩时间。子阶段仅用于排序。
- 零命中只在连续的 UTC 采样日内计算，每天必须有对应规则的评估。
- 只分析结构化事实，不接受提示词、工具参数、路径或输出正文。

## 使用入口

- [离线报告](../PuddingHarnessAudit.Cli/Program.cs)
- [组件测试](../../Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj)
