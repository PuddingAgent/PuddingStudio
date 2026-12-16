# PuddingCoreTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingCore](../PuddingCore/code_map.md) · 定位：跨层契约、领域模型、状态机与纯策略的进程内单元测试套件。

| 目录 | 覆盖领域 |
|------|----------|
| [Goals/](Goals/) · [Tasks/](Tasks/) · [TaskPlanning/](TaskPlanning/) | Goal 合同/状态机/证据裁定与任务规划契约 |
| [Platform/](Platform/) · [Core/](Core/) · [Runtime/](Runtime/) · [Configuration/](Configuration/) | 平台仓储与思考强度契约、配置解析与原子写文件 |
| [Agents/](Agents/) · [SubAgents/](SubAgents/) · [Orchestration/](Orchestration/) · [Swarm/](Swarm/) | Agent、子代理池、多 Agent 编排与 Swarm 契约 |
| [MessageFabric/](MessageFabric/) · [Events/](Events/) · [Observability/](Observability/) | 消息总线路由策略、事件命名、出站报文指纹与请求捕获 |
| [Tools/](Tools/) · [Skills/](Skills/) · [Classification/](Classification/) · [Panels/](Panels/) | 工具、技能、安全分类与交互面板契约 |
| [Vision/](Vision/) · [Voice/](Voice/) · [Memory/](Memory/) · [Documents/](Documents/) · [Improvement/](Improvement/) · [Serialization/](Serialization/) · [Services/](Services/) | 多模态视觉/语音、记忆与序列化模型测试 |
| 根目录 `*Tests.cs` | LLM 网关协议、消息序列规范化、请求归因与 Goal 结算纯逻辑测试 |
