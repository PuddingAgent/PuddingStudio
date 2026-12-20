# PuddingConfigTransfer

独立的 .NET 10 配置迁移命令。部署方式见[运维手册](../../../Docs/13_runbooks/PuddingStudio-Linux-Core-Web.md)。

- [Program.cs](Program.cs) 提供 export、preview、import 和 verify 命令。导入需独占目标数据目录。
- [ConfigFiles.cs](ConfigFiles.cs) 选取模型、语音和智能体参数，保留实例身份，备份并替换配置。
- [Envelope.cs](Envelope.cs) 对整个传输包加密和验证。
- [InstanceVault.cs](InstanceVault.cs) 通过产品保管箱和本机保护器读写对应服务商的密钥。主密钥不进入迁移包。
- [集成测试](../../../Tests/Pudding.RuntimePlatform.Tests/PuddingConfigTransfer/ConfigTransferTests.cs) 覆盖参数范围、篡改、冲突、事务及凭据复用。
