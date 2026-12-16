# PuddingWebApiTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingAgent](../PuddingAgent/code_map.md) · [PuddingPlatform](../PuddingPlatform/code_map.md) · 定位：Core Web API 控制器与鉴权契约的进程内集成/单测套件（基于 `CustomWebApplicationFactory`）。

| 路径 | 覆盖领域 |
|------|----------|
| [CustomWebApplicationFactory.cs](CustomWebApplicationFactory.cs) · [JwtHelper.cs](JwtHelper.cs) | 测试宿主装配与 JWT 鉴权夹具 |
| [Tools/](Tools/) | 工具相关 Web API 与模板工具 ID 契约测试 |
| 根目录 `*Tests.cs` | 对话与 Steering、审批鉴权与功能、Goal/Steps API、引导与构建标识及 Fake LLM 控制器回归 |
