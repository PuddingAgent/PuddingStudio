# PuddingPlatformTests 代码地图

> 上级索引：[Tests](../../Tests/code_map.md) · 对应源码：[PuddingPlatform](../PuddingPlatform/code_map.md) · 定位：平台层进程内单元测试套件（不依赖真实宿主或外部服务）。

| 目录 | 覆盖领域 |
|------|----------|
| [Controllers/](Controllers/) | Web API 与 External API v1 控制器契约、鉴权、Task/Goal/Voice/Stats 等端点回归 |
| [Services/](Services/) | 会话状态与事件流、首屏读模型与投影、Message Fabric、Goal/Task 调度、Agent 文件服务、语音与存储治理测试 |
| [Security/](Security/) | External Access Token 签发、鉴权、Schema 引导与用量合并测试 |
| [Diagnostics/](Diagnostics/) | SQL 语句级归一化与统计拦截器、诊断 DTO 契约测试 |
| [Infrastructure/](Infrastructure/) · [Middleware/](Middleware/) · [Tools/](Tools/) | SQLite 拦截器、迁移、异常处理中间件与平台工具测试 |
