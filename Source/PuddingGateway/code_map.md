# PuddingGateway 代码地图

> 上级索引：[Source](../code_map.md) · L2 适配器，承载 LLM 传输和消息通道。

## LLM 适配器

| 入口 | 职责 |
|------|------|
| [LlmGatewayFactory](Llm/LlmGatewayFactory.cs) | 按调用创建网关，绑定本次请求的媒体能力与文件上传客户端 |
| [OpenAiLlmGateway](Llm/OpenAiLlmGateway.cs) | Chat Completions 与服务商兼容参数 |
| [ResponsesLlmGateway](Llm/ResponsesLlmGateway.cs) | Responses、续行与逐次发送预算 |
| [AnthropicMessagesLlmGateway](Llm/AnthropicMessagesLlmGateway.cs) | Messages、思考内容与工具调用 |
| [LlmVisualInputPlanner](Llm/LlmVisualInputPlanner.cs) | 图片预检、请求预算与 [DeepSeek Files](Llm/DeepSeekFilesApiClient.cs) 上传 |
| [DashScopeVisualReasoningProvider](Llm/DashScopeVisualReasoningProvider.cs) | 流式视觉推理事件转换 |

## 消息通道

| 入口 | 职责 |
|------|------|
| [GatewayAdapterHost](GatewayAdapterHost.cs) | 消息通道注册、连接与生命周期 |
| [Adapters/](Adapters/) | CLI、邮件、Web Chat 通道 |
| [Models/](Models/) | 连接身份 |

## 依赖边界

- [工程](PuddingGateway.csproj)仅直接引用 PuddingCore。保留原协议实现的 C# 命名空间。
- [网关契约](../PuddingCore/Abstractions/ILlmGateway.cs)与[工厂契约](../PuddingCore/Abstractions/ILlmGatewayFactory.cs)由 Core 定义，Host 负责注册实现。
- Runtime 选择协议、冻结路由并提供对应网络出口的客户端，不引用本程序集。
- Responses 的发送与估算共用 [ResponsesPayload](../PuddingCore/Models/ResponsesPayload.cs) 编码，避免工具结构或字符转义不一致。
