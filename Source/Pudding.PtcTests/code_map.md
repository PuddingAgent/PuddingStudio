# Pudding.PtcTests 代码地图

[组件入口](../Pudding.Ptc/code_map.md) · [测试工程](Pudding.PtcTests.csproj)

- [PtcFixture](PtcFixture.cs) 提供合成宿主、阻塞门和内存传输，用于控制并发顺序和模拟故障。
- [PtcDispatchTests](PtcDispatchTests.cs) 覆盖并发、独占、预算、等待、取消和排空。
- [PtcProtocolTests](PtcProtocolTests.cs) 覆盖声明一致性、帧校验、输出上限及引用边界。
- [PtcProcessTests](PtcProcessTests.cs) 通过真实 Windows Worker 检查隔离、进程回收和 TypeScript 编排。

## 独立运行

使用 .NET 10 的 `dotnet test Source/Pudding.PtcTests/Pudding.PtcTests.csproj`，将 `--artifacts-path`、`--results-directory`、覆盖率和日志指向本次运行的独立 `.work` 目录。
Windows 进程用例使用 Program Files 下 nodejs 目录中的固定版本 node.exe 作为离线来源，在测试输出目录创建私有副本。哈希不符时拒绝执行。测试无需模型凭据、业务数据或后端进程。
