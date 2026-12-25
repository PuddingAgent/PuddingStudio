# PuddingAuthentication 代码地图

[上级索引](../code_map.md) · [工程](PuddingAuthentication.csproj) · [组件测试](../../Tests/Pudding.Components.Tests/PuddingAuthentication/)

账号验证组件独立于 HTTP、用户仓储和令牌签发。调用方提供时钟、数据目录、密钥和密码哈希函数。

| 入口 | 职责 |
|---|---|
| [TotpAlgorithm](TotpAlgorithm.cs) | RFC 6238 验证、时间步、防重放及扫码地址 |
| [MfaChallengeStore](MfaChallengeStore.cs) | 限量、限时、绑定客户端的单次挑战 |
| [PasskeyService](PasskeyService.cs) | WebAuthn 注册与登录验证，校验访问来源、设备验证和凭据归属 |
| [通行密钥存储](UserMfaStore.Passkeys.cs) | 凭据唯一性、签名计数与吊销 |
| [UserMfaStore](UserMfaStore.cs) | 每个账号独立的安全状态、种子加密和一次性恢复码 |

状态由持有数据目录租约的单一宿主写入。验证和消费在同一账号锁内完成，持久化成功后才返回验证结果。
