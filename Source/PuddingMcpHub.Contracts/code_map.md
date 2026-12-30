# 外部 Hub 契约

[Source](../code_map.md) · [工具适配](../PuddingMcpHub/code_map.md)

- [目录、动作与后端接口](ExternalHubContracts.cs)用于外部工具和工作区应用之间的调用。
- [绑定模型](ExternalAgentBindingModels.cs) · [智能体操作](AgentActions.cs) · [操作标识](ExternalHubOperation.cs)
- 只依赖 Agent Hub 与 MCP Server 的契约，不持有绑定文件或会话状态。
