# PuddingMechanicalGates 代码地图

[Source](../code_map.md) · [独立工程](PuddingMechanicalGates.csproj) · [G1 测试](../../Tests/Pudding.Components.Tests/PuddingMechanicalGates/)

本组件在交付与语义验收之间执行确定性检查。仅依赖 .NET 基础类库。

## 调用入口

| 入口 | 用途 |
|---|---|
| [MechanicalStaticGateRunner](MechanicalStaticGateRunner.cs) | 校验交付、按序短路、生成和核验存证 |
| [MechanicalGateReceipt](MechanicalGateReceipt.cs) | 请求、检查明细、失败结果、签名存证 |
| [GateOptions](GateOptions.cs) | [工作区静态门禁配置](../../Docs/06_config/static-gates.md) |

## 执行边界

| 入口 | 职责 |
|---|---|
| [GatePaths](GatePaths.cs) | 双向校验 Git 工作树登记，拒绝主工作树和链接跳转 |
| [GitHygiene](GitHygiene.cs) | 写入范围、文件大小、包管理器和凭据特征 |
| [GatePlan](GatePlan.cs) | 变更匹配、项目引用图与命令顺序 |
| [GateProcess](GateProcess.cs) | 工作目录、命令超时、输出字节上限和取消 |

## 关键约束

- 调用方从可信分派记录取得仓库、工作树、分支和写入范围。
- 必选失败只返回诊断。调用方决定会话续推与阶段流转。
- 仅签发通过结果。跨进程读取存证后用原请求和同一工作区密钥核验。
- 命令开始前与结束后均检查交付提交及工作树状态。

[设计方案](../../Docs/12_features/2027-01-01-调度策略模板全链路串联-静态代码门禁与生命周期多轮续航架构设计.md)
