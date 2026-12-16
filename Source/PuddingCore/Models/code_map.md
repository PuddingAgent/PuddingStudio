# PuddingCore / Models 代码地图

> 上级索引：[PuddingCore](../code_map.md) · 定位：对话消息、LLM 协议、工具调用、多模态指令、消息总线与记忆规划的跨层模型。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [ChatMessage.cs](ChatMessage.cs) · [LlmContentPart.cs](LlmContentPart.cs) · [ChatMessageMultimodalNormalizer.cs](ChatMessageMultimodalNormalizer.cs) | 消息模型、ADR-077 typed 内容部件与多模态归一 | 文本模型仅接收 `artifact://` 占位 |
| [LlmOptions.cs](LlmOptions.cs) · [LlmResponse.cs](LlmResponse.cs) · [LlmContinuationState.cs](LlmContinuationState.cs) | LLM 请求选项/归因、响应终态与跨工具轮次回放态 | `MeasureLlmRequest` 只计量不发布；`FinishReason` 透传截断态 |
| [LlmMessageSequenceNormalizer.cs](LlmMessageSequenceNormalizer.cs) | Provider 发送前消息序列规范化 | 显式 `IsContextSummary` 投影为 user，不从正文猜摘要 |
| [MessageFabricModels.cs](MessageFabricModels.cs) | 跨 Agent 消息投递模型与策略 | 区分内置与外部适配器目标 |
| [AgentContextEnvelope.cs](AgentContextEnvelope.cs) · [AgentEvent.cs](AgentEvent.cs) · [HookEventNames.cs](HookEventNames.cs) | 上下文信封、Agent 事件与 Hook 事件名 | — |
| [AgentReplyImageDirective.cs](AgentReplyImageDirective.cs) · [AgentReplyImageGenerationDirective.cs](AgentReplyImageGenerationDirective.cs) · [AgentReplyVoiceDirective.cs](AgentReplyVoiceDirective.cs) | 回复内嵌图片/生图/语音指令解析 | — |
| [MemoryMaintenancePlanModels.cs](MemoryMaintenancePlanModels.cs) · [MemoryWriteCommandModels.cs](MemoryWriteCommandModels.cs) | 记忆维护计划与写入命令模型 | — |
| [AudioTranscriptionModels.cs](AudioTranscriptionModels.cs) · [AudioTranscodingModels.cs](AudioTranscodingModels.cs) · [OmniRealtimeModels.cs](OmniRealtimeModels.cs) | 语音转写、转码与全双工实时模型 | — |
