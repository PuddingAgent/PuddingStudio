# PuddingComputer.Worker

Windows 窗口执行进程。每次从继承的标准输入读取一个有界请求，只在标准输出写一帧。独立于宿主装载 FlaUI 和 WinRT。

- [Program.cs](Program.cs) 管理管道、超时、桌面互斥与进程退出（支持 `--readonly-sampler` 独立只读采样模式，默认单次执行路径不变）。
- [ReadOnlySamplerLoop.cs](ReadOnlySamplerLoop.cs) M4-2 按窗口授权常驻只读采样回路：仅校验窗口身份/完整性/授权有效期并输出 32×18 灰度缩略图，不走 `WindowDriver`/`WindowConsent`/`WindowMessages`，不切前台，异常立即退出。
- [WindowDriver.cs](WindowDriver.cs) 核对窗口、授权范围、用户活动和控件身份，编排观察与操作。
- [WindowAccess.cs](WindowAccess.cs) 在弹窗与控件访问前比较 Worker 和目标进程的实际完整性级别。
- [WindowConsent.cs](WindowConsent.cs) 在独立 STA 线程显示带倒计时的本机授权窗口，默认拒绝。
- [ControlProjection.cs](ControlProjection.cs) 生成控件引用和变化指纹，隐藏受保护内容。
- [WindowCapture.cs](WindowCapture.cs) 按窗口采集 WGC 图像。来源见 [MIT 声明](LICENSE.DeepSeek.txt)。
- [WindowVisual.cs](WindowVisual.cs) 将未缩放的 WGC 图像与窗口边界对齐，生成编号图及局部像素摘要。
- [WindowMessages.cs](WindowMessages.cs) 仅向目标窗口所属进程投递点击、滚轮和字符消息。
- [连接组件](../PuddingComputer.Connection/code_map.md) · [测试](../../Tests/Pudding.Computer.Windows.Tests/code_map.md)
