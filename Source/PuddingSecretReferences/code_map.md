# PuddingSecretReferences


> 源指纹: Source/PuddingSecretReferences/**=3-6dfda8368993 · 条目数: 2 · 最近整理: 2026-11-22
| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `CredentialReference.cs` | 环境变量与 vault 引用的凭据解析 | `CredentialReference` | `BootstrapSecretFile.cs` | 未解析或解密失败必须明确拒绝，不得回传占位符 |
| [SecretProtection.cs](SecretProtection.cs) | 按操作系统和用途选择密钥保护器 | `ISecretProtector`、`SecretProtection` | Windows DPAPI、Linux 服务凭据 | 启动缓存与 KeyVault 用途隔离 |
| [BootstrapSecretFile.cs](BootstrapSecretFile.cs) | 启动前凭据缓存 | `BootstrapSecretFile` | `SecretProtection` | 损坏时拒绝读取和覆盖 |

叶组件不引用产品程序集。Guardian 和 Desktop 仅链接启动缓存和保护器源码。
