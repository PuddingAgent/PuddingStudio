# PuddingComputer.Connection

仅依赖契约和 BCL。宿主只持有窗口会话与进程通信对象，不在此加载 UIA。

- [ComputerWindowSession.cs](ComputerWindowSession.cs) 按运行身份管理窗口授权、快照消费和增量比较。
- [ComputerWorkerProcess.cs](ComputerWorkerProcess.cs) 从固定产品路径启动短生命周期的 [Worker](../PuddingComputer.Worker/code_map.md)，请求取消或超时后销毁该进程。
- [WindowProtocol.cs](WindowProtocol.cs) 定义进程间消息、截图坐标映射和长度限制。调用方不能选择可执行文件或传入像素校验值。
- [ReadOnlySamplerProtocol.cs](ReadOnlySamplerProtocol.cs) M4-2 按窗口授权独立只读采样器协议与常驻进程通道（`ReadOnlyWindowSamplerProcess`），通过 `--readonly-sampler` 复用单进程、仅返回灰度缩略图、绝不签发凭据或刷新授权、异常即销毁进程。
- [测试](../../Tests/Pudding.Components.Tests/code_map.md)
