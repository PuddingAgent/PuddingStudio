# PuddingNode.Scheduler 代码地图

[工程](PuddingNode.Scheduler.csproj) · [独立测试](../../Tests/PuddingNode.Scheduler.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 节点选择

- [NodeScheduler](NodeScheduler.cs) 对控制面提供的不可变时点数据做一次选择，无计时器和外部调用。
- 先按可用性、凭据有效性、治理策略、精确能力、隔离要求、污点和容量过滤。已分配阶段必须匹配原节点、槽位与租约。
- 按缓存、负载、网络和稀缺能力分别计 35、30、20、15 分。同分按节点 ID 排序。无候选时返回拒绝原因，排队、分配和释放由调用方完成。
