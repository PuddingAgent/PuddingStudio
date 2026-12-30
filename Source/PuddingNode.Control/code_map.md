# PuddingNode.Control 代码地图

[工程](PuddingNode.Control.csproj) · [独立测试](../../Tests/PuddingNode.Control.Tests/) · [运维与接口](../../Docs/13_runbooks/分布式执行节点控制面.md)

## 入口

- [NodeListener](NodeListener.cs) 为节点反连创建独立的 HTTP/2 服务，只映射 NodeChannel。
- [NodeControl](NodeControl.cs) 装配配对、注册、连接、调度与节点选择。配对时由控制面限定工作区。
- [NodeTelemetry](NodeTelemetry.cs) 保存有界心跳历史，处理按需 Ping 与限频能力重探测。资源指标只供展示，调度能力取固定策略与探测结果的交集。
- [NodeRegistry](NodeRegistry.cs) 持久化节点、令牌摘要、智能体占用、任务覆盖和管理审计。节点展示属性按允许的键和值过滤。新进程须重新握手。
- [RemoteNode](RemoteNode.cs) 固定工作区、智能体、任务与阶段租约，实现执行环境端口。
- [OperationCheckpoints](OperationCheckpoints.cs) 在 Core 保存普通命令与 CLI 会话的原请求、连续输出和最终回执。启动时先恢复 Broker 游标，重连只续读。
- [CliCheckpoints](CliCheckpoints.cs) 仅对同一租约的 CLI 回合开放审批答复，等待原节点重连。
- [RemoteOperation](RemoteOperation.cs) 接收按序输出，校验回执，按原操作编号续接。结果未知时禁止重发副作用。

## 约束

- 只依赖执行契约、节点协议、CA、Broker 与 Scheduler。宿主通过 DI 提供配置、日志和补丁解析。
- 操作只接受同一工作区的显式目标。节点不可用时拒绝派发，暂停派单允许在途操作完成。
- 未绑定智能体由调用方保留本机路径。普通用户只读，管理授权由宿主 API 执行。
