# PuddingTools.Routing 代码地图

[上级索引](../code_map.md) · [工程](PuddingTools.Routing.csproj) · [独立测试](../../Tests/PuddingTools.Routing.Tests/)

## 入口

- [RemoteToolRouter](RemoteToolRouter.cs) 实现[审批后路由接口](../PuddingCore/Runtime/DistributedNodePorts.cs)，按[工具执行位置](../PuddingCore/Tools/ToolExecutionLocality.cs)区分工作区、控制面与专用能力。
- 通过[执行端口](../PuddingExecution.Contracts/IRemoteToolResolver.cs)选择节点、取得截止时间并执行操作。工作区工具仅在未绑定时返回本机路径，选路失败或节点不支持时返回失败。
- [共享参数](../PuddingTools.Contracts/code_map.md)与本地工具使用同一套反序列化规则。文本补丁交给节点端口准备，简单替换通过编辑回调执行。
- 只将最后一次确认的节点回执投影为审计证据。预览或写入前失败时保留已有的读取回执。

## 编译边界

L3 只直接引用 PuddingCore、PuddingTools.Contracts 与 PuddingExecution.Contracts。节点连接、协议、数据库和依赖注入由外部提供。
