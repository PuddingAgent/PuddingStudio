# PuddingNode.Protocol 代码地图

[工程](PuddingNode.Protocol.csproj) · [独立测试](../../Tests/PuddingNode.Protocol.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 线上协议

- [node.proto](Protos/node.proto) 是字段编号与服务定义的唯一来源。构建生成客户端与服务基类，工程无其他项目引用。
- Join 核销一次性注册密钥。默认 Plain 和单向 Tls 返回 node_token，Connect 使用 Bearer 加标准 Base64 编码的令牌。Plain 明文传输，仅用于可信网络。
- Mtls 用 CSR 换取证书，Connect 与 Rotate 使用对端证书。各模式均由节点主动打开双向流，首帧 Hello 不携带可自报的节点身份。
- Hello 的 supports_probes 标记允许控制面发送 Ping 和 ReprobeCapabilities。心跳可附带 NodeMetrics，缺失值与零值分开处理。
- [NodeTools](NodeTools.cs) 定义隐式工具基线、CLI 名称与可探测的 Shell。Hello 和重探测快照将工具清单、探测键与调度标签分开传输。
- ExecuteCommand 保存 ToolCall 的原始字节与 SHA-256，重试不能重新编码。重连以新世代号和已确认输出序号续读。
- OperationReceipt 携带按操作汇总的出站拒绝规则、主机摘要、端口和次数，节点身份由接收连接确定。
- gRPC over HTTP/2 与本地 UDS 共用消息定义。传输监听、证书装载和执行器由适配方提供。
