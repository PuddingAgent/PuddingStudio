# Pudding.Contracts 代码地图

> 上级索引：[Source](../code_map.md) · 定位：Desktop ↔ Core 平台与传输无关的契约叶程序集（仅 BCL，`ProjectReference=0`、`PackageReference=0`，编译期强制无 UI/HTTP/gRPC/DI 依赖）。

## 核心契约文件

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [Identity.cs](Identity.cs) | 实例、进程启动、操作、关联与连接世代标识 | `DesktopInstanceId` 非 PID；`ConnectionGeneration` 每次重连递增 |
| [DesktopCallContext.cs](DesktopCallContext.cs) | 调用上下文（UTC Deadline、OperationId 与 `BrowserCaller`） | 页面目标显式放 DTO，禁止隐式“当前激活 Tab” |
| [DesktopProtocolVersion.cs](DesktopProtocolVersion.cs) | 协议协商版本区间与 `TryNegotiate` | — |
| [Capabilities.cs](Capabilities.cs) | 能力目录真源（`DesktopCapabilities`）、执行特性与握手协商校验 | 未实现不声明；越权授予即整次协商失败 |
| [CapabilityErrors.cs](CapabilityErrors.cs) | 领域错误码、默认 `Retryable`/`MayHaveSideEffects` 与脱敏错误对象 | 不承载脚本/URL/剪贴板/页面正文；未知线名 fail-closed |
| [CapabilityResult.cs](CapabilityResult.cs) | 类型化成功/失败结果包装（跨进程不用异常表达业务失败） | `default(CapabilityResult<T>)` 为未初始化态，读取直接抛错 |

## 子目录

| 目录 | 职责 |
|------|------|
| [Desktop/](Desktop/) | `DesktopCapabilityRequest` / `DesktopCapabilityResponse` 判别联合与各能力 DTO（导航、脚本、页面状态、快照、定位、交互、面板渲染、Shell 等） |
| [Computer/](Computer/) | Computer Use 跨进程桌面观察与输入控制契约 |
| [Audit/](Audit/) | 跨进程能力调用审计形状定义 |
