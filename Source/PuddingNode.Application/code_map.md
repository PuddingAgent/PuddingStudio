# PuddingNode.Application 代码地图

> [Source](../code_map.md) · 节点装配、绑定与远端 CLI 选择

- [DistributedNodeServices](DistributedNodeServices.cs) 依据启动配置注册监听器、节点绑定与工具路由。
- [CLI 选路端口](../PuddingExecution.Contracts/IRemoteCliResolver.cs) 和节点绑定共享同一控制实例。节点不可用时禁止回退本机。
