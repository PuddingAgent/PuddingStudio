# PuddingNode.Control 代码地图

[工程](PuddingNode.Control.csproj) · [独立测试](../../Tests/PuddingNode.Control.Tests/) · [运维与接口](../../Docs/13_runbooks/分布式执行节点控制面.md)

## 入口

- [NodeEndpoint](NodeEndpoint.cs) 校验监听地址、端口、传输模式和 PFX。默认 TLS，显式开启的明文入口按连接来源限制可信网段。
- [NodeListener](NodeListener.cs) 为节点反连创建独立的 HTTP/2 服务，只映射 NodeChannel。mTLS 允许无客户端证书首次 Join，Connect 和 Rotate 必须拿到已验证的 TLS 对端证书。
- [NodeControl](NodeControl.cs) 装配配对、注册、连接、证书轮换、调度与节点选择。工作区由控制面限定，令牌按传输模式分开恢复。
- [NodeTelemetry](NodeTelemetry.cs) 保存有界心跳历史，处理按需 Ping 与限频能力重探测。资源指标只供展示，调度能力取固定策略与探测结果的交集。
- [NodeEvents](NodeEvents.cs) 按工作区发布有效状态变更与低磁盘告警，订阅有界，慢读者不阻塞控制面。
- [NodeOperations](NodeOperations.cs) 只投影操作元数据，取消请求经原 Broker 发往匹配的工作区和节点。[NodeAudit](NodeAudit.cs) 以工作区为边界按游标查询管理审计。
- [NodeRegistry](NodeRegistry.cs) 持久化节点、凭据摘要或签发根关联、旧证停用时间、智能体占用、任务覆盖和管理审计。节点展示属性按允许的键和值过滤。新进程须重新握手。
- [RemoteNode](RemoteNode.cs) 固定工作区、智能体、任务与阶段租约，实现执行环境端口和[工作区工具执行端口](../PuddingExecution.Contracts/IRemoteToolResolver.cs)。
- [OperationCheckpoints](OperationCheckpoints.cs) 在 Core 保存普通命令与 CLI 会话的原请求、连续输出和最终回执。启动时先恢复 Broker 游标，重连只续读。
- [CliCheckpoints](CliCheckpoints.cs) 仅对同一租约的 CLI 回合开放审批答复，等待原节点重连。
- [RemoteOperation](RemoteOperation.cs) 接收按序输出，校验回执，按原操作编号续接。新操作在授予租约前检查工具支持。结果未知时禁止重发副作用。

## 约束

- 依赖执行契约、节点协议、CA、Broker、Scheduler 和 [文本补丁](../PuddingTools.TextPatch/code_map.md)。宿主选择读改写模式时，控制面解析单文件补丁，节点负责有界读和原子写。直接派发模式沿用编辑端口。
- 操作只接受同一工作区的显式目标。节点不可用时拒绝派发，暂停派单允许在途操作完成。
- 未绑定智能体由调用方保留本机路径。普通用户只读，管理授权由宿主 API 执行。
- 普通改绑保留原工作区检查。管理员强制解绑仅允许从 Offline、Fenced、Revoked 回到本机，解除占用与成功审计在同一事务中提交。
