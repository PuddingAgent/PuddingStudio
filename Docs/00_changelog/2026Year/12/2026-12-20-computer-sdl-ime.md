---
title: Windows 桌面输入支持单修饰键长按与 SDL 短按
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "在独立快照上复现并修复 Shift 无法限时按住、SDL 窗口漏掉同批按下与释放的问题。"
categories: [docs, changelog]
tags: [computer, windows, sdl, ime]
related_docs: []
related_files: [Source/PuddingComputer.Windows/WindowsDesktopInput.cs, Source/PuddingHost/Tools/ComputerStepTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs, Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Windows/DesktopInputTests.cs, Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Windows/DesktopStepTests.cs, Tests/PuddingHost.Tests/Tools/ComputerUseCompositionTests.cs]
slug: changelog-2026-12-20-computer-sdl-ime
draft: false
---

# Windows 桌面输入支持单修饰键长按与 SDL 短按

任务 `3436b0ac52604cf4a1051ebd3e6fb6db`。从 `dae698e` 创建独立工作树，按路径和内容核对主树里的 8 个修改文件与 9 个新文件，排除无关文档。基线提交 `b5ecb36` 同时在 [PuddingProbes.slnx](../../../../PuddingProbes.slnx) 登记已有的 StardewEntry 探针，未改主树文件。基线提交门禁跑了 11 个测试工程，无新增失败。

## 评估与改动

- [WindowsDesktopInput](../../../../Source/PuddingComputer.Windows/WindowsDesktopInput.cs) 的共用校验先前拒绝单独的修饰键。现在可显式按住 Shift、Ctrl（含 Control）和 Alt 1 至 1000 毫秒。继续拒绝长按组合键和 Win/Meta，检查已按下的键并在取消、失焦或异常时尝试释放。Shift 会切换模式，调用前后需核对状态。
- 在前台焦点就是顶层 `SDL_app` 的窗口，默认左右单击和普通单键改为先按下，保持 80 毫秒后再释放。原先同一批提交按下、释放，之后才等 80 毫秒，按帧取状态的客户端可能漏读。显式正时长优先。普通桌面默认行为、双击、组合键、文本输入保持原样。两个入口的 [computer_step](../../../../Source/PuddingHost/Tools/ComputerStepTool.cs) 与 [computer_input](../../../../Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs) 均已更新参数说明，并同步[桌面操作指引](../../../../.pudding/skills/desktop-fast-step/SKILL.md)和[组件地图](../../../../Source/PuddingComputer.Windows/code_map.md)。
- [DesktopStep](../../../../Source/PuddingComputer.Windows/DesktopStep.cs) 检查调用者、焦点、布局和输入时间戳。[ComputerDesktopSession](../../../../Source/PuddingComputer.Windows/ComputerDesktopSession.cs) 负责单次观察、坐标映射及落点附近像素比对。外部输入导致 `desktop_input_changed` 时应重新观察，不能重放。[DesktopFrameGate](../../../../Source/PuddingComputer.Windows/DesktopFrameGate.cs) 仅用缩略图变化和静稳区间选择返回时机。保留这些保护和反馈语义。系统接受事件和画面变化均不能证明操作生效。

## 验收与边界

- [DesktopInputTests](../../../../Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Windows/DesktopInputTests.cs) 与 [DesktopStepTests](../../../../Tests/Pudding.Computer.Windows.Tests/PuddingComputer.Windows/DesktopStepTests.cs) 的原始 30 项通过。使用扩展测试对照旧实现，41 项中 11 项失败。修复后定向 41/41，包含在 Windows 项目全量 180/180 中。[ComputerUseCompositionTests](../../../../Tests/PuddingHost.Tests/Tools/ComputerUseCompositionTests.cs) 通过 1/1，覆盖两个入口共享会话、描述和校验。StardewEntry 与 ComputerUseSmoke 均构建成功，后者有一条 WindowsBase 版本冲突警告 MSB3277。
- 独立编译 7 个单点变异，每个均执行 41 项。恢复旧修饰键禁令、允许 Win、恢复同批点击、恢复同批单键、缩短至 1 毫秒、覆盖显式点击时长、扩到普通窗口，依次触发 7、2、3、3、3、1、2 项失败。变异只作用于临时副本。
- 本机通过独立编译的 `ComputerDesktopSession.Observe/Step` 调用同一游戏窗口，PID 35440，HWND 30083434，客户区 2560×1369。测试期间窗口曾失焦，从第 1 天背包菜单恢复观察时已是第 2 天屋内，未确认跨日原因。重新核对焦点和现场后，微软拼音打开状态保持 1，两次 Shift 90 毫秒令转换模式从 0 到 1 再到 0，松开后 Shift 均未按下。A 键成功移动。
- 第 2 天回到农场，角色面朝下，斧头在第 1 格，杂草在左侧相邻格。22:24:30 与 22:24:43 先后使用基线、修复版默认单击同一图像点 (717,342)，均映射到屏幕 (1434,708)，均派发两个事件。基线杂草仍在，修复版一次点击后角色转向左侧、杂草碎裂，随后只等待，确认目标消失且第 6 格得到纤维。最后按 E 打开背包，停在第 2 天 08:40。未单独验证 X 的游戏绑定，未重启或部署宿主。
