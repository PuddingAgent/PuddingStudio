---
title: PuddingStudio 解锁后计算器与字符映射表实测
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-30
status: active
description: "DeepSeek Flash 在真实会话中完成计算器按键和看图加法、字符映射表选字，以及经本机授权的高级查看切换和恢复。"
categories: [docs, reports]
tags: [computer-use, windows, deepseek, chat]
related_docs: [Docs/14_reports/2026-12-16-PuddingStudio真实会话电脑操作验收.md, Docs/13_runbooks/Computer-Use.md]
related_files: [Source/PuddingHost/Tools/ComputerObserveTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs, Source/PuddingStudio.Api/RealtimeDesktop/ComputerWindowTools.cs]
slug: reports-studio-live-chat-unlocked-windows-20261216
draft: false
---

# PuddingStudio 解锁后计算器与字符映射表实测

DeepSeek Flash 在真实会话中完成计算器按键和看图加法、字符映射表选字，以及经本机授权的高级查看切换和恢复。

## 环境和验收方式

接续[锁屏阶段记录](2026-12-16-PuddingStudio真实会话电脑操作验收.md)。本轮开始前，主实例已由另一部署更新。实测使用 Guardian 请求 `588debb60f7b4bbf845f42e7f30cf1a3` 对应的 Desktop 50476 和 Core 29032，电脑操作包为 1.1.0。Core 和 Worker 所用 Windows 组件的 SHA-256 均为 `93CEF6FD7E683803C5679AD248D483F3D3C8029B1F2218DD7142D842ACE0DB1B`。核对桌面可交互，未重新部署。

沿用工作台独立会话 `af06039b5c63462889420fa72fc51354`。通过工作台正式聊天接口发出自然语言任务，按 `turnId` 读取会话事件，以 `usage.recorded`、工具参数、回执、原图和独立控件读回验证。模型为 `deepseek-flash`。测试者指定目标窗口，在测试前协助激活前台。模型自行决定按键、截图区域和点击目标。未直接调用工具替模型输入，也未测试自行启动或查找应用。

| 任务 | 成功回合 | 耗时 | 有效操作与回读 |
|---|---|---:|---|
| 计算器键盘编辑 | `ce5b4628627a4d43a29012508d132e37` | 21.26 秒 | 6 次按键，7 次观察 |
| 计算器看图加法 | `acf901d9cb1e43dbb64f3e4efcfad24b` | 23.39 秒 | 3 次点击，4 次观察 |
| 字符映射表选字 | `35ecf1b195f2443683855e6800e1500a` | 37.73 秒 | 2 次点击，6 次观察 |
| 字符映射表控件操作 | `92d94a095d6b49a884ac0e4ef28e062a` | 41.46 秒 | 2 次切换，3 次控件及窗口图像回读，含本机确认 |

耗时为服务端受理至回合完成。前三轮每轮另有一次目标窗口查询。11 次前台输入均由 `win32-sendinput` 派发，工具回执为 `dispatched`，每次均有后续截图。第四轮通过 `computer_snapshot` 和 `computer_act` 操作控件。共 20 次图像回读，其中数字 73 和初始未展开的画面各出现两次，保留 18 张不同的原图，已按图像编号核对 SHA-256 前 32 位。统计仅涵盖表中四个回合，其他尝试单列。

## 计算器

独立计算器顶层句柄为 12913870。键盘输入前后原生焦点均在该目标。实际事件与画面如下。

| 事件序号 | 动作 | 观察原图 |
|---|---|---|
| 209 | 初始 | [0](../20_resources/Images/computer-use/2026-12-16/08-chat-calc-0.png) |
| 212 → 215 | 7 | [7](../20_resources/Images/computer-use/2026-12-16/09-chat-calc-7.png) |
| 218 → 221 | 3 | [73](../20_resources/Images/computer-use/2026-12-16/10-chat-calc-73.png) |
| 224 → 227 | 5 | [735](../20_resources/Images/computer-use/2026-12-16/11-chat-calc-735.png) |
| 230 → 233 | Backspace | [73](../20_resources/Images/computer-use/2026-12-16/10-chat-calc-73.png) |
| 236 → 239 | 9 | [739](../20_resources/Images/computer-use/2026-12-16/12-chat-calc-739.png) |
| 242 → 245 | F9 | [−739](../20_resources/Images/computer-use/2026-12-16/13-chat-calc-negative.png) |

下一轮从[保留的 −739](../20_resources/Images/computer-use/2026-12-16/14-chat-calc-start.png)开始。模型依次点击[加号](../20_resources/Images/computer-use/2026-12-16/15-chat-calc-add.png)、[数字 8](../20_resources/Images/computer-use/2026-12-16/16-chat-calc-8.png)和[等号](../20_resources/Images/computer-use/2026-12-16/17-chat-calc-result.png)。三个目标编号依次为 26、17、25，均来自对应的最新图像。最终表达式与数值一致。

![计算器显示 −739 加 8 等于 −731](../20_resources/Images/computer-use/2026-12-16/17-chat-calc-result.png)

## 字符映射表

独立前台选字窗口的进程为 59908，句柄为 38343518。模型在[完整画面](../20_resources/Images/computer-use/2026-12-16/18-chat-charmap-start.png)上找到字符区，主动截取[网格局部](../20_resources/Images/computer-use/2026-12-16/19-chat-charmap-crop.png)，点击候选编号 1 后，[悬浮提示](../20_resources/Images/computer-use/2026-12-16/20-chat-charmap-unicode.png)出现大写 A 和 U+0041。随后模型又截取[按钮区域](../20_resources/Images/computer-use/2026-12-16/21-chat-charmap-button.png)，用这次观察的候选编号 1 点击“选择”。[完整回读](../20_resources/Images/computer-use/2026-12-16/22-chat-charmap-result.png)显示“复制字符”框已有 A，[局部回读](../20_resources/Images/computer-use/2026-12-16/23-chat-charmap-zoom.png)可见放大的字母。

独立读取窗口辅助功能树，编辑框 104 的值为 A，文字控件 501 为“U+0041: 拉丁文大写字母 A”。未点击“复制”，没有剪贴板工具调用。窗口保持选字结果。

![已选中大写字母 A，复制字符框显示 A](../20_resources/Images/computer-use/2026-12-16/22-chat-charmap-result.png)

## 高级查看切换与恢复

在原字符映射表窗口（进程 62080，句柄 528628），用户在本机确认本轮窗口访问。模型通过名称和角色找到唯一的“高级查看”复选框。两次操作都使用了紧邻其前、属于该窗口的不同快照和对应的控件引用，动作均为 `toggle`。两次工具回执为 `dispatched`，随后各有一次完整控件回读和 WGC 窗口图像。

| 阶段 | 会话事件序号 | 复选框 | 控件数 | 窗口原图 |
|---|---|---|---:|---|
| 初始 | 529 | Off | 189 | [477 × 430](../20_resources/Images/computer-use/2026-12-16/24-chat-charmap-normal.png) |
| 开启 | 532 → 535 | On | 236 | [477 × 579](../20_resources/Images/computer-use/2026-12-16/25-chat-charmap-expanded.png) |
| 恢复 | 538 → 541 | Off | 189 | [477 × 430](../20_resources/Images/computer-use/2026-12-16/24-chat-charmap-normal.png) |

独立读取辅助功能树，确认出现“字符集”“分组依据”和“搜索”，恢复后这些控件消失。恢复前后对应的两张未展开原图 SHA-256 完全相同。

![展开后新增字符集、分组与搜索控件](../20_resources/Images/computer-use/2026-12-16/25-chat-charmap-expanded.png)

## 其他尝试与限制

- 回合 `c2bbfe629c47490e9ea6e16216d3b6ae` 首次尝试聚焦计算器时收到 `native_focus_not_acquired`，模型停止，未发键。重新激活目标后才完成键盘任务。
- 回合 `a4bffc6bc9c44804a2a8e05287dcbfdf` 等待本机确认约 55 秒后超时，返回 `observation_worker_failed`，未调用 `computer_act`。回合 `65f887ff303a4949a1dbe014f05bfb75` 已获确认，但检测到用户输入，工具返回 `user_active`。模型重新观察，确认复选框仍为 Off 后结束该轮。最后一轮重新获得用户授权后完成切换和恢复。
- 回合 `9857d75cfb444ffa893cab70c059bf53` 在空白“复制字符”框尝试按 4，系统收下按键，但前后原图相同，独立读取仍为空。模型停止，未继续输入。没有证据确认未生效的具体原因。

本轮结束后，窗口工具的会话授权均已撤销。测试助手已恢复 Web 受限模式并停用，终端、网络和文件写入能力仍然关闭。主实例 Guardian 为 `healthy`，就绪接口返回 200。
