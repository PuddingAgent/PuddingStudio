# PuddingAgentRuntimeBridge

该组件定义执行 Provider 与规范回合之间的协议，只依赖 .NET 基础类库。

| 入口 | 职责 |
|---|---|
| [IAgentRuntimeBridge.cs](IAgentRuntimeBridge.cs) | 每次执行绑定一个已受理的 attempt，声明能力，接收文本或续接请求，返回有序事件，按能力处理审批。执行取消使用调用方的令牌。 |
| [BridgeInvocation.cs](BridgeInvocation.cs) | 校验工作区、智能体、用户、会话、Provider 修订和调用来源，限定续接句柄及审批单的归属。 |

事件游标按 attempt 判断重复、缺号和终态。持久化与刷新回放由调用方的规范账本负责。`ToolCheckpoint` 要求工具能力，仅用于运行进度，不写入账本。

本机 CLI 执行、回执恢复和工具授权由[外部执行桥](../PuddingCliRuntime/code_map.md)实现。
