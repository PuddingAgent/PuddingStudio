# PuddingNode.CA 代码地图

[工程](PuddingNode.CA.csproj) · [独立测试](../../Tests/PuddingNode.CA.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 配对与信任边界

- [PuddingNodeCA](PuddingNodeCA.cs) 默认 Plain，无需证书、域名或根指纹。Invite 绑定策略，Enroll 核销一次性注册密钥。Plain 与单向 Tls 传空 CSR，返回 32 字节随机令牌。Tls 由传输层校验服务端证书。
- 控制面只保存 AuthenticateToken 返回的节点编号、SHA-256 摘要和模式，重建时通过 registeredTokens 恢复。原始令牌交节点保管。凭据和配对报文均不可写入日志。
- Mtls 使用调用方管理的 P-384 签名根。[NodeCertificates](NodeCertificates.cs) 在节点生成 P-256 私钥和 CSR，配对前用 VerifyServer 校验主机名、证书链及根指纹。Rotate 只接受已完成双向认证的对端及新密钥。
- [RevokedNodeRegistry](RevokedNodeRegistry.cs) 管理节点、令牌摘要和证书序列号，先发布变更再串行保存最新快照。持久层由调用方注入，Reload 只能收紧已有授权。
