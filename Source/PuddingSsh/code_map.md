# PuddingSsh 代码地图

> 上级索引：[Source](../code_map.md) · 定位：SSH 远程执行与 SFTP 传输叶子组件（`ProjectReference=0`，仅封装 `SSH.NET`；公开契约不暴露第三方类型）。

## 目录结构

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Contracts/](Contracts/) | 目标/限额/请求/结果/传输契约与最小端口（`ISshClient`、`SshHostContext`、`SshIdentityMaterial`） | [SshPorts.cs](Contracts/SshPorts.cs) · [SshLimits.cs](Contracts/SshLimits.cs) · [SshTransferContracts.cs](Contracts/SshTransferContracts.cs) |
| [Validation/](Validation/) | `known_hosts`/pin 校验、POSIX 执行封装、本地/远端路径策略与请求校验 | [SshTrustSnapshot.cs](Validation/SshTrustSnapshot.cs) · [SshKnownHostsParser.cs](Validation/SshKnownHostsParser.cs) · [SshPosixCommand.cs](Validation/SshPosixCommand.cs) · [SshRequestValidator.cs](Validation/SshRequestValidator.cs) |
| [Execution/](Execution/) | 独占连接协调器、并发/队列准入、有界双流采集、资源租约与清理隔离区 | [SshOperationCoordinator.cs](Execution/SshOperationCoordinator.cs) · [SshBoundedOutputCollector.cs](Execution/SshBoundedOutputCollector.cs) · [SshOperationLifetime.cs](Execution/SshOperationLifetime.cs) · [SshResourceLease.cs](Execution/SshResourceLease.cs) |
| [Transport/](Transport/) | `SSH.NET` 建连工厂、独占执行会话与 SFTP 传输会话 | [SshNetTransportFactory.cs](Transport/SshNetTransportFactory.cs) · [SshNetTransportSession.cs](Transport/SshNetTransportSession.cs) · [SshSftpTransferSession.cs](Transport/SshSftpTransferSession.cs) |
| [Diagnostics/](Diagnostics/) | 稳定错误码、异常分类器、退出×输出完整性裁决与有界诊断文本 | [SshDiagnostics.cs](Diagnostics/SshDiagnostics.cs) · [SshFailureClassifier.cs](Diagnostics/SshFailureClassifier.cs) · [SshOutcomePolicy.cs](Diagnostics/SshOutcomePolicy.cs) |

## 关键不变量

- **默认拒绝主机密钥**：握手回调在 `ConnectAsync` 前安装；无法解析的 `known_hosts`（通配/否定/CA）整份 fail-closed；`@revoked` 按密钥生效；pin 指纹按出示 blob 现算。
- **有界终止与输出**：操作总预算在受理时冻结；stdout/stderr 共享固定缓冲、禁止整份 `ReadToEnd`；无退出证据不得伪造 `exit=0`。
- **边界职责**：不解析 DataRoot/Agent 主体、不做审批或持久化；前置合同见 [ADR-096](../../Docs/07_architecture/110ADR-096SSH执行前置围栏与有界终止ADR.md)。
