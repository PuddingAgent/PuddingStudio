# 工作区智能体 Hub

| 入口 | 用途 |
|---|---|
| [HubGateway](HubGateway.cs) | 调度方打开回合并持有租约。内存网关在同一临界区完成授权、额度检查、去重、投递及事件记录。 |
| [Hub 契约](../PuddingAgentHub.Contracts/IHubTurnEndpoint.cs) | 消息端点只访问回合绑定的身份、同伴和收件箱。 |
| [Studio 回合](../PuddingHost/Services/StudioChatHubTurn.cs) | 同伴轮可按授权查看本人当前分配的卡并留言。已绑定任务的回合进一步限于该卡，写入时在事务内复核归属。 |
| [命令适配器](../PuddingHubShim/HubCommandAdapter.cs) | 根据驱动探测结果选择通道，解析严格 JSON 命令。 |
| [回合管道](../PuddingHubShim/HubTurnPipe.cs) | 以当前 Windows 用户和回合工作进程为边界的本机请求入口，取消时关闭连接。 |
| [设计与施工清单](../../Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md) | 线程生命周期、驱动挂载和后续投递调度。 |
