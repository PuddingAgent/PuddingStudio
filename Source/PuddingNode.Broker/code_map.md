# PuddingNode.Broker 代码地图

[工程](PuddingNode.Broker.csproj) · [独立测试](../../Tests/PuddingNode.Broker.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 连接与操作回执

- [NodeBroker](NodeBroker.cs) 从已通过 mTLS 的对端证书取得身份，查询控制面策略。重连换代和吊销会关闭旧流及其子流。
- [NodeConnection](NodeConnection.cs) 暴露有界出站队列和关闭信号。适配器须把 Closed 关联到传输取消并在流退出时调用 Disconnect。
- [OperationLedger](OperationLedger.cs) 以操作编号绑定节点和请求摘要。重复请求仅续传或回放，异载荷返回 invalid_request 并触发 Conflict。回执保留 24 小时，断线不删除结果未知的记录。
- 单读者按序提交 Receive。输出落到可靠存储后再调用 AcknowledgeOutput。调用方负责审批、工作区与租约分配、冲突审计和降级事件处理。
- 账本与连接世代号驻留进程内。节点持久账本和控制面重启恢复由节点代理及宿主适配器承接。
