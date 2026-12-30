# PuddingExecution.Contracts 代码地图

[工程](PuddingExecution.Contracts.csproj) · [独立测试](../../Tests/PuddingExecution.Contracts.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 契约入口

- [IExecutionEnvironment](IExecutionEnvironment.cs) 聚合文件、Shell、终端、Git、CLI、制品和专用能力七个端口。阶段内的有状态调用共享同一份 StageLease。
- [ICliSessionPort](ICliSessionPort.cs) 为常驻 CLI 提供同租约的派发、续接和审批答复接口。
- [IRemoteToolResolver](IRemoteToolResolver.cs) 选择工作区节点，IRemoteToolNode 执行工具和编辑操作。未绑定返回空值，选路失败抛出异常，只有确认回执可作为执行证据。
- [ExecutionModels](ExecutionModels.cs) 定义节点、操作、策略、能力和只读环境摘要。控制面确定工作区、信任区、隔离档和并发上限。
- [NodeIdentity](NodeIdentity.cs) 定义传输模式、令牌摘要、证书指纹和认证接口。默认 Plain，Tls 和 Mtls 由控制面显式选择。
- 仅依赖 BCL。操作编号跨重试保持不变。输出按序号续读，断线时不推断终态。
