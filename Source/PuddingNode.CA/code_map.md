# PuddingNode.CA 代码地图

[工程](PuddingNode.CA.csproj) · [独立测试](../../Tests/PuddingNode.CA.Tests/) · [分布式执行方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 配对与信任边界

- [NodeCertificates](NodeCertificates.cs) 在节点生成 P-256 密钥和签名请求。首次发送配对码之前，TLS 回调须用 VerifyServer 校验主机名、服务端证书链和安装指令中的根证书指纹。
- [PuddingNodeCA](PuddingNodeCA.cs) 使用调用方管理的 P-384 根证书。Invite 绑定策略，Enroll 核销配对码并分配全新身份。Rotate 只接受已完成 mTLS 认证的对端及新密钥。
- [RevokedNodeRegistry](RevokedNodeRegistry.cs) 管理节点和序列号，先发布变更再串行保存最新快照。持久层由调用方注入，Reload 只能收紧已有授权。
- 调用方负责安全保管本机私钥、写入配对结果、在剩余有效期低于 30% 时触发轮换。任何配对码或私钥均不可记入诊断输出。
