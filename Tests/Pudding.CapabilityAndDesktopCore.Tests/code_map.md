# Pudding.CapabilityAndDesktopCore.Tests

[上级地图](../code_map.md) · [测试工程](Pudding.CapabilityAndDesktopCore.Tests.csproj)

能力通道、Browser.AgentTools 与无 UI 桌面组件共用一个跨平台 xUnit 套件。
用 `--filter "Component=PuddingBrowser.AgentTools"` 一起运行来自两个入口的浏览器工具测试。各组件保留原命名空间，按类标注 `Component`。

[进程边界](CapabilitySuiteBoundary.cs) 检查宿主和 UI 依赖。协议两端的独立依赖约束由 [生产闭包检查器](../Pudding.TestCommon/ProductionBoundaryVerifier.cs) 和各自的项目声明共同验证。仓库定位、等待与测试时钟来自 [共享测试库](../Pudding.TestCommon/)。

## 组件目录

- [Pudding.Contracts](Pudding.Contracts/)
- [Pudding.Rpc.Protocol](Pudding.Rpc.Protocol/)
- [Pudding.CapabilityBroker](Pudding.CapabilityBroker/)
- [Pudding.CapabilityBroker.AspNetCore](Pudding.CapabilityBroker.AspNetCore/)
- [Pudding.DesktopConnection](Pudding.DesktopConnection/)
- [Pudding.DesktopService](Pudding.DesktopService/)
- [Pudding.DesktopSurface.Browser](Pudding.DesktopSurface.Browser/)
- [PuddingBrowser.AgentTools](PuddingBrowser.AgentTools/)
- [PuddingBrowser.Extension](PuddingBrowser.Extension/)
- [PuddingDesktop.Foundation](PuddingDesktop.Foundation/)
- [PuddingDesktop.Guardian](PuddingDesktop.Guardian/)
- [PuddingDesktop.Diagnostics](PuddingDesktop.Diagnostics/)
