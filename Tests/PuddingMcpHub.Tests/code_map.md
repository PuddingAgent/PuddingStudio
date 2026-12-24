# 外部智能体 Hub 独立测试

[测试索引](../code_map.md) · [组件入口](../../Source/PuddingMcpHub/code_map.md)

[ExternalHubTests](ExternalHubTests.cs) 通过真实 IPv4 回环服务测试 MCP 与本机 JSON 客户端。后端使用模拟同伴，隔离 Core 和真实工作区。临时目录覆盖绑定删除、收件箱游标裁剪和 Windows 文件占用。模拟故障覆盖发送额度与审计隔离。
