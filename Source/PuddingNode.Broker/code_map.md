# PuddingNode.Broker 代码地图

[工程](PuddingNode.Broker.csproj) · [独立测试](../../Tests/PuddingNode.Broker.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 连接与操作回执

- [NodeBroker](NodeBroker.cs) 通过 [INodeAuthenticator](../PuddingExecution.Contracts/NodeIdentity.cs) 校验 Bearer 或 mTLS 对端证书，再查询控制面策略。生产工程无需引用 CA。重连换代和吊销会关闭旧流及其子流。
- 适配器从传输上下文取得真实模式和唯一的 authorization 值。Plain 为默认值，单向 TLS 须传 Tls。禁止从 Hello 读取凭据或切换模式。
- [NodeConnection](NodeConnection.cs) 暴露有界出站队列和关闭信号。仅对声明支持的连接周期发送 Ping，出队到匹配 Pong 之间用控制面单调时钟计时。适配器须把 Closed 关联到传输取消并在流退出时调用 Disconnect。
- [NodeToolSet](NodeToolSet.cs) 校验握手与重探测声明，推导旧节点基线并解析工具别名。能力检查仅限制新执行，续传与回放仍校验原始请求摘要。
- [OperationLedger](OperationLedger.cs) 以操作编号绑定节点和请求摘要。重复请求仅续传或回放，异载荷返回 invalid_request 并触发 Conflict。回执保留 24 小时，断线不删除结果未知的记录。
- 单读者按序提交 Receive。输出落盘后再调用 AcknowledgeOutput。终态校验通过后，Receive 调用持久化回调，成功后才发送最终确认。调用方负责审批、工作区与租约分配、冲突审计和降级事件处理。
- 账本与连接世代号驻留进程内。控制面可通过 RestorePending 恢复已持久化的请求摘要和输出游标，再次派发同请求时仅续读。
