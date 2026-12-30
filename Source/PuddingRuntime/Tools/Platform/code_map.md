# 工具注册与执行平台

## 工具入口

| 入口 | 职责 |
|---|---|
| [PuddingToolServiceCollectionExtensions](PuddingToolServiceCollectionExtensions.cs) | 注册内置工具、策略、授权服务和执行服务 |
| [PuddingToolRegistry](PuddingToolRegistry.cs) | 汇总静态、动态、工作区和上下文工具，生成模型定义，执行时解析目标并通过防火墙 |
| [AuditLogger](AuditLogger.cs) | 本机结果与远端回执按任务和操作编号写入执行审计，出站拒绝单独记录。见[查询方法](../../../../Docs/08_how_debuge/02-日志位置与埋点约束.md) |
| [ToolPermissionPolicyService](ToolPermissionPolicyService.cs) | 评估可见性与授权等级 |
| [ToolInvocationService](ToolInvocationService.cs) | 设置调用轨迹，验证参数，传递执行身份，检查工作区工具权限并记录状态 |
| [HarnessToolCompatibilityAdapter](HarnessToolCompatibilityAdapter.cs) | 处理普通调用中的别名与参数适配 |
| [ToolLoopInstructionBuilder](ToolLoopInstructionBuilder.cs) | 生成工具循环的使用指导 |

## 绑定到只读样本

- [PtcReadOnlyBridge](PtcReadOnlyBridge.cs) 通过[独立组件](../../../Pudding.Ptc/code_map.md)接受 TypeScript 编排。[PtcReadCatalog](PtcReadCatalog.cs) 固定目录、文本读取和按需启用的[只读搜索](../BuiltIns/Search/ScopedFileSearch.cs)。真实工作区的四个工具共享[单轮源码视图](../BuiltIns/Files/ScopedCodeFiles.cs)，不按模型路径重新打开文件。固定样本模式继续按哈希和句柄授权。
- [ToolExecutionBinding](ToolExecutionBinding.cs) 固定实际工具对象。执行服务在防火墙前后核对同一实例，按序授权和提交，只有获准的独立文件读取可以并行。
- [PtcTurn](../../Services/AgentExecution/PtcTurn.cs) 在两个主循环中选定模式、冻结单一入口并管理预算。私有 `run_code` 和子工具共用调用服务及防火墙。参见[试点手册](../../../../Docs/13_runbooks/PTC只读试点.md)。
- 样本提供者负责在整个执行期间持有不可变视图，逐路径、逐结果核验，确认事件记录和排空。缺少样本时不得退回当前目录。
- [真实调用链测试](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Tools/PtcReadOnlyBridgeTests.cs) 覆盖绑定、作用域、工具权限、等待状态及汇总输出。
