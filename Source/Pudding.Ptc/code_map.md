# Pudding.Ptc 代码地图

独立的编程式工具调用执行器。上层传入已冻结的绑定和本轮共享预算，负责真实权限、工作区与持久记账。

## 调用入口

| 入口 | 职责 |
|---|---|
| [PtcRunner](PtcRunner.cs) | 每个实例共享程序和执行槽。可提前自检并保留单次使用的隔离进程，未使用时必须释放。调度器串行接收、准备和提交 |
| [PtcContracts](PtcContracts.cs) | 预算、截止时间、调用标识、宿主回调及票据。仅票据主体可并行 |
| [PtcCatalog](PtcCatalog.cs) | 冻结工具名，从同一份闭合类型生成声明并校验双向 JSON |
| [PtcProtocol](PtcProtocol.cs) | 长度前缀、帧形状、重复字段和深度约束 |
| [PtcSourceSnapshot](Windows/PtcSourceSnapshot.cs) | 在宿主侧校验目录与文件句柄，按显式目录、读取授权和内容检查生成单轮源码视图。Worker 没有文件系统访问权 |
| [工程文件](Pudding.Ptc.csproj) | 嵌入启动脚本，编译时禁止项目和第三方包依赖 |

## Windows 进程边界

- [PtcPackage](Windows/PtcPackage.cs) 从可信离线文件准备全新私有目录，校验固定的 Windows x64 Node 24.21.0 和内嵌脚本。目录须由宿主专管，准备完成后不能移动。
- [IsolatedProcess](Windows/IsolatedProcess.cs) 在挂起状态设置 Job，核对令牌、权限及限制。启动失败拒绝运行，退出清理所属临时配置文件。
- [PtcNative](Windows/PtcNative.cs) 封装进程、句柄、AppContainer、令牌与资源上限的系统调用。
- [worker.cjs](Worker/worker.cjs) 执行启动探针，在新进程中擦除 TypeScript 类型并提供 `tools`、`inspect`。只有宿主可以授予工具能力。

## 不变量

- 每轮复用同一份 `PtcBudget`。每个根和已接收子项各计一次。
- 仅成功发出的子调用占用序号。程序失败时只传递约定的 `PtcProgramFault` 类别，不传异常正文或堆栈。
- 相同调用、独占调用受提交顺序约束。程序退出时未完成的调用必须取消。
- `DrainIncomplete` 表示未确认排空，调用方须隔离相关上下文，禁止自动重试。
- [组件测试入口](../../Tests/Pudding.Components.Tests/code_map.md) · [方案](../../Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md)
