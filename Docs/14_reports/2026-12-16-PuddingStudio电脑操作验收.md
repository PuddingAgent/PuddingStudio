---
title: 2026-12-16 PuddingStudio 电脑操作验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-30
status: active
description: "对比两种 Windows 完整性级别下的跨进程行为，在隔离的 PuddingStudio Core 中验证计算器前台输入、字符映射表窗口授权、控件操作与截图读回。"
categories: [docs, reports]
tags: [computer-use, windows, uia, verification]
related_docs: [Docs/13_runbooks/Computer-Use.md, Docs/00_changelog/2026Year/12/2026-12-16-PuddingStudio窗口权限预检.md]
related_files: [Source/PuddingComputer.Worker/WindowAccess.cs, Source/PuddingComputer.Worker/WindowDriver.cs, Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs, Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs, Source/PuddingHost/Tools/ComputerObserveTool.cs, Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs]
slug: reports-studio-computer-use-2026-12-16
draft: false
---

# 2026-12-16 PuddingStudio 电脑操作验收

PuddingStudio 的隔离 Core 在 Windows 计算器中通过前台按键和截图点击完成了 `427 + 3 = 430`。在 Windows 字符映射表中，用户确认访问后，独立 Worker 通过 UI Automation 打开并恢复“高级查看”，三次控件读回与窗口截图一致。

## 跨进程权限对照

Windows 登录会话相同，Core 和测试窗口的完整性级别均为 8192。旧测试可执行文件继承了输出目录的低完整性标签，实际启动的 Worker 为 4096。加入[预检](../../Source/PuddingComputer.Worker/WindowAccess.cs)后，两个发布目录下的 Worker EXE 具有相同的 SHA-256，均为 `480F15A8E760D410B04137662F3957A2D40D8EC3A44F7CA79CCA039FF948524E`。

| 测试条件 | 观察与操作结果 |
|---|---|
| 初始低完整性副本 | 4 个节点，WGC 拒绝访问，控件调用结果未知，按钮触发 0 次 |
| 加入预检后的低完整性副本 | 访问控件前返回 `worker_integrity_too_low`，没有重试或改发前台输入 |
| 普通用户目录下的新发布副本 | 9 个节点，窗口 PNG 为 246×129。写入中文读回一致，旧控件指纹被拦截，Invoke 和后台消息共触发 2 次按钮事件 |

独立夹具只针对自己创建的测试窗口提供已知窗口身份，使用真实进程和标准流通信，未测试人工弹窗。未修改 ACL、系统设置或进程权限。发布与故障处理见[运行手册](../13_runbooks/Computer-Use.md)和[组件记录](../00_changelog/2026Year/12/2026-12-16-PuddingStudio窗口权限预检.md)。

## Windows 计算器实测

使用包含 `398ff39` 代码的 Release win-x64 发布程序集。测试入口按 DesktopChild 模式构建并初始化 [PuddingApplicationHost](../../Source/PuddingHost/Hosting/PuddingApplicationHost.cs)，使用独立数据目录。通过 [IToolInvocationService](../../Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs) 调用真实的 [computer_input](../../Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs) 与 [computer_observe](../../Source/PuddingHost/Tools/ComputerObserveTool.cs)。未启动生产监听端口，未向模型发送数据，未改动已有实例。

前台准备使用独立的桌面工具协助激活本次新打开的计算器，PuddingStudio 再核实焦点。计算器窗口由系统框架承载，验证时同时检查框架窗口句柄、所属进程与计算器子窗口进程。所有数字和按钮操作均由 PuddingStudio 发出。每个点击步骤单独初始化 Core，针对同一计算器重新观察，先比对图像，再用本次观察 ID 和图像坐标执行一次。首轮点击前的图像与之前截图不一致，测试程序中止了该次点击，人工复核新图后才继续。

| 操作 | 独立观察到的界面结果 | 原始图像的 SHA-256 前 32 位 |
|---|---|---|
| 依次按 4、2、7 | [显示 427](../20_resources/Images/computer-use/2026-12-16/01-digits.png) | `f87c0da54cda0ff0723ab1c34f3e0210` |
| 点击加号 | [表达式为 427 +](../20_resources/Images/computer-use/2026-12-16/02-add.png) | `232a19cca206e8dbcbec87bd290fd34c` |
| 点击 3 | [第二个数为 3](../20_resources/Images/computer-use/2026-12-16/03-operand.png) | `fba0dc89965d5fd70f9ecb8957147395` |
| 点击等号 | [表达式为 427 + 3 =，结果为 430](../20_resources/Images/computer-use/2026-12-16/04-result.png) | `5bd7070b6f872a37268e035543b83c8d` |

![PuddingStudio 截取的 Windows 计算器最终结果](../20_resources/Images/computer-use/2026-12-16/04-result.png)

## Windows 字符映射表实测

使用上文相同的 Release win-x64 隔离发布副本，核实 Worker EXE 的 SHA-256 与权限对照组一致。测试进程以 DesktopChild 模式初始化 Core，使用独立数据目录，针对新启动的 `charmap.exe` 核对进程和窗口归属。每一步均通过正式工具调用服务派发。

隔离测试会话给 [computer_snapshot 和 computer_act](../../Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs) 配置了两分钟的临时工具授权。窗口访问另走 [Worker 本机确认](../../Source/PuddingComputer.Worker/WindowDriver.cs)。首次观察请求读取控件、窗口图像和控制权限，确认后执行器才返回首张快照。整个测试没有自动点击授权弹窗。

在每张快照中，测试程序按角色 `CheckBox`、名称“高级查看”和支持的 `toggle` 动作选择唯一目标。两次操作分别提交当次的 `snapshot_id` 和 `element_ref`。操作仅返回 `dispatched`，随后分别重新观察，以控件状态和 WGC 图像判定效果。

| 阶段 | 复选框 | UIA 节点数 | WGC 原图 | SHA-256 前 32 位 |
|---|---|---:|---|---|
| 初始 | Off | 189 | [477 × 430](../20_resources/Images/computer-use/2026-12-16/05-charmap-before.png) | `0311f26b27512eab79f21581bb5906ea` |
| 第一次切换 | On | 236 | [477 × 579](../20_resources/Images/computer-use/2026-12-16/06-charmap-expanded.png) | `b963ddb0fbc061e687b50212dd8e8556` |
| 第二次切换 | Off | 189 | [477 × 430](../20_resources/Images/computer-use/2026-12-16/07-charmap-restored.png) | `dca334f149a018bd2ea1a620bdbc23fd` |

初始观察耗时 5999 毫秒，含本机确认时间。后两次观察分别为 543 和 495 毫秒。两次操作分别为 257 和 300 毫秒。以上均为单次实测。展开后可见字符集、分组和搜索字段，恢复后这些字段消失，复选框与窗口尺寸均回到初始状态。焦点高亮有变化，未要求恢复前后逐像素相同。随后确认测试进程退出。

![高级查看展开后的窗口截图](../20_resources/Images/computer-use/2026-12-16/06-charmap-expanded.png)

## 验收边界

- Windows 前台焦点受限时，工具会阻止输入。独立“关于 Windows”测试中一次按键后目标消失，缺少独立的退出证明，未计入通过项。独立桌面检查工具截图报 `D3D11CreateDevice 0x80070057`，本报告图像均取自 Core 保存的原始 PNG。
- 字符映射表验证了真实系统应用的本机窗口确认、UIA 控件切换和 WGC 截图。工具调用由测试程序编排，未测试聊天界面的模型自主规划、不同厂商的应用或已安装客户端的升级。未重启用户正在使用的两套桌面实例。
- 复核时从新计算器窗口开始，先核实前台与窗口归属，按上述顺序逐步操作，每次变化后重新截图。窗口位置、DPI、主题和鼠标状态均可能影响图像，不跨次复用本报告的像素坐标或摘要。
