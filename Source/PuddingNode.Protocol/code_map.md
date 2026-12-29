# PuddingNode.Protocol 代码地图

[工程](PuddingNode.Protocol.csproj) · [独立测试](../../Tests/PuddingNode.Protocol.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 线上协议

- [node.proto](Protos/node.proto) 是字段编号与服务定义的唯一来源。构建生成客户端与服务基类，工程无其他项目引用。
- Join 用于首次配对，Rotate 与 Connect 使用已认证连接。节点主动打开 Connect 双向流，首帧 Hello 不携带可自报的节点身份。
- ExecuteCommand 保存 ToolCall 的原始字节与 SHA-256，重试不能重新编码。重连以新世代号和已确认输出序号续读。
- gRPC over HTTP/2 与本地 UDS 共用消息定义。传输监听、证书装载和执行器由适配方提供。
