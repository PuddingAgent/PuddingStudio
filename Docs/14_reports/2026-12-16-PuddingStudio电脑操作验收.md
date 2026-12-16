---
title: 2026-12-16 PuddingStudio 电脑操作验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: active
description: "对比两种 Windows 完整性级别下的跨进程行为，在隔离的 PuddingStudio Core 中驱动 Windows 计算器并核对截图。"
categories: [docs, reports]
tags: [computer-use, windows, uia, verification]
related_docs: [Docs/13_runbooks/Computer-Use.md, Docs/00_changelog/2026Year/12/2026-12-16-PuddingStudio窗口权限预检.md]
related_files: [Source/PuddingComputer.Worker/WindowAccess.cs, Source/PuddingComputer.Worker/WindowDriver.cs, Source/PuddingRuntime/Tools/Platform/ToolInvocationService.cs, Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs, Source/PuddingHost/Tools/ComputerObserveTool.cs]
slug: reports-studio-computer-use-2026-12-16
draft: false
---

# 2026-12-16 PuddingStudio 电脑操作验收

PuddingStudio 的隔离 Core 调用真实前台工具，在 Windows 计算器中完成了 `427 + 3 = 430`。新窗口 Worker 的跨进程交互在自建应用上通过。真实计算器测试和 Worker 测试使用不同的工具路径。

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

## 验收边界

- Windows 前台焦点受限时，工具会阻止输入。独立“关于 Windows”测试中一次按键后目标消失，缺少独立的退出证明，未计入通过项。独立桌面检查工具截图报 `D3D11CreateDevice 0x80070057`，本报告图像均取自 Core 保存的原始 PNG。
- 尚未验证真实第三方窗口的用户确认和 `computer_snapshot`、`computer_act` 联合流程。未测试聊天界面模型自主规划，也未重启或验收用户正在使用的桌面实例。
- 复核时从新计算器窗口开始，先核实前台与窗口归属，按上述顺序逐步操作，每次变化后重新截图。窗口位置、DPI、主题和鼠标状态均可能影响图像，不跨次复用本报告的像素坐标或摘要。
