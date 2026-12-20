# Pudding.Computer.Windows.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.Computer.Windows.Tests.csproj) · [并行设置](AssemblyTestSettings.cs)

Windows、UI 自动化、Worker 和基准运行器共用 Windows WPF 测试工程。

| 组件 | 运行筛选条件 |
|---|---|
| [PuddingComputer.Windows](PuddingComputer.Windows/) | `TestCategory=Component.PuddingComputer.Windows` |
| [PuddingComputer.UIAutomation](PuddingComputer.UIAutomation/) | `TestCategory=Component.PuddingComputer.UIAutomation` |
| [PuddingComputer.Worker](PuddingComputer.Worker/) | `TestCategory=Component.PuddingComputer.Worker` |
| [PuddingComputer.BenchmarkRunner](PuddingComputer.BenchmarkRunner/) | `TestCategory=Component.PuddingComputer.BenchmarkRunner` |

目标平台为 `net10.0-windows10.0.19041.0`，启用 WPF。按桌面构建约定以 `-m:1` 串行构建，功能测试使用复制到测试目录的 Worker。只读采样性能测试通过构建生成的 `SamplerWorker.path` 找到 Worker 工程输出，在独立加载上下文中计时。测试期间需保留两个工程的构建输出。
