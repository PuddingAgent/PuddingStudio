# Pudding.Legacy.P2P

[上级索引](../code_map.md) · [历史方案的裁决](../../Docs/12_features/2026-12-30-瘦节点与胖节点架构决策与开源方案调研.md)

这里仅维护旧的局域网直连协议。新节点使用 [Node 控制面](../PuddingNode.Control/)。

- [LegacyPeerModule.cs](LegacyPeerModule.cs) 注册发现服务及宿主注入的直连消息委托。此 L5 适配器仅引用 PuddingCore 契约。
- [P2pController.cs](P2pController.cs) 保留管理员 ping、peers、message 路由。Host 显式登记 MVC 应用部件。
- [MdnsDiscoveryService.cs](MdnsDiscoveryService.cs) 实现 UDP 广播和 HTTP 探活。启停顺序由 Host 的连接器生命周期维护。`P2P:DiscoveryEnabled` 只控制发现。
