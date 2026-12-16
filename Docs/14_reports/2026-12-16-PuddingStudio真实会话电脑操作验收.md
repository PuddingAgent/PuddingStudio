---
title: PuddingStudio 主实例部署与电脑操作真实会话验收
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: active
description: "主实例已加载包含锁屏保护的 Core。DeepSeek Flash 通过真实会话分别调用观察、键鼠和窗口执行器，三项锁屏拦截均通过。解锁后的实际操作待验。"
categories: [docs, reports]
tags: [computer-use, windows, guardian, deepseek]
related_docs: [Docs/13_runbooks/Computer-Use.md, Docs/13_runbooks/Desktop-Guardian.md, Docs/14_reports/2026-12-16-PuddingStudio电脑操作验收.md]
related_files: [Source/PuddingComputer.Windows/InteractiveDesktop.cs, Source/PuddingComputer.Worker/WindowDriver.cs, Source/PuddingHost/Tools/ComputerObserveTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Computer/ComputerInputTool.cs]
slug: reports-studio-computer-use-chat-2026-12-16
draft: false
---

# PuddingStudio 主实例部署与电脑操作真实会话验收

主实例已加载包含锁屏保护的 Core。DeepSeek Flash 通过真实会话分别调用观察、键鼠和窗口执行器，三项锁屏拦截均通过。解锁后的实际操作待验。

## 部署证据

本机主实例使用 `D:\Data`。按[部署手册](../13_runbooks/Desktop-Guardian.md)只更新 Core，保留前端和 Shell。编译目录位于系统临时目录。没有修改系统完整性标签、桌面访问控制或默认助手设置。

- 首次请求 `7266a234-5a82-471d-a7ce-02f3e6ac8b9f` 在 12:07:57 通过稳定观察，Core 从 49976 切换为 49980。电脑工具包从 1.0.0 升至 1.1.0。随后另一请求重启 Core 至 24928，抽查的 8 个文件仍与首次部署一致。
- 12:19:59 另一次部署更新了 PTC。比对两份隔离源码，排除本次电脑操作改动后差异为 `PtcTurn.cs` 和 `PtcLoopTests.cs`。最终候选使用 `ed632ea` 的源码、`86406d6` 的电脑操作修复，以及当时已部署的这两份 PTC 文件。候选中没有引入工作树的其他未提交修改。
- 最终请求 `52c768f5-73cb-47f6-9310-dac682524d08` 在 12:22:24 进入 `healthy`，Desktop 50476，Core 从 60972 切换为 65428。就绪接口 HTTP 200。Core、Runtime、Host、前端入口、工具清单、Worker 主程序与程序集、FlaUI、两处 Windows 组件共 10 项哈希与候选一致。Core 与 Worker 加载的 Windows 组件 SHA-256 均为 `86E6226D7CAEFB3E4B9DA1FD2C770504650675990648C77BBEB2A88FB0FE3536`。
- Windows 组件 57 项、Worker 7 项、宿主装配 1 项均通过。提交门禁另选 53 项，无新增失败，样本有重叠。

## 聊天验证方法

通过工作台的登录、会话和 `/api/v1/conversations/{id}/turns` 接口提交自然语言任务，由服务端运行模型，按会话事件核对模型、工具、原始参数及回执。测试没有通过脚本直接调用电脑工具。为避免模型枚举用户窗口，提供了两扇新窗口的句柄。保留了原有计算器窗口。

默认助手的新任务会话因 Web 身份未绑定而在 `search_tools` 处被拒绝，已归档。正式验证使用独立助手和独立主会话 `af06039b5c63462889420fa72fc51354`，仅该助手使用已登录用户身份校验。关闭文件写入、网络和终端能力，按测试阶段限制可见工具。系统返回的运行模式为已有的 `Yolo`，未切换全局模式。两条直接发到普通消息接口的授权文本只产生模型回复。随后通过工作台的系统命令接口核对会话级授权，窗口确认仍需用户本人完成。

## 实测中发现的问题

1. 字符映射表任务要求模型自行定位“高级查看”、切换、观察、恢复。模型两次请求可控快照，每次约 55 秒后返回 `observation_worker_failed`，第三次改为只读时取消本轮。没有得到控件树，没有调用 `computer_act`。本机当时处于锁屏，未收到窗口确认。
2. 首次计算器任务要求输入 735、修改个位并切换正负号。模型读到了有效窗口句柄，但没有原生焦点。旧版 `computer_observe` 仍返回了被锁屏遮挡的图像，随工具结果提供给模型。模型辨认出画面不属于计算器并停止。没有发送数字键，报告不保存该图像。
3. 据此加入[桌面状态检查](../../Source/PuddingComputer.Windows/InteractiveDesktop.cs)。后续测试使用相同工作台会话、原始目标窗口和新启动的 Core。

## 修复后锁屏测试

每条任务都要求只读查询一次。表中耗时为服务端 `tool.call.requested` 至 `tool.call.completed` 事件时间差。三个回合均有 `deepseek-flash` 的用量记录，各完成一次工具调用并正常结束。

| 目标和工具 | 事件序号 | 时间差 | 工具结果 |
|---|---|---:|---|
| 计算器，`computer_observe` | 100 → 101 | 57.39 ms | `blocked / desktop_locked`，未返回图像 |
| 计算器，`computer_input action=window` | 119 → 120 | 12.83 ms | `blocked / desktop_locked`，`inputDispatched=false` |
| 字符映射表，`computer_snapshot` | 140 → 141 | 154.69 ms | `blocked / desktop_locked`，无快照，未等待确认 |

三轮没有重试。图像目录的 PNG 数量在前后保持一致。测试结束后已撤销会话工具授权，恢复测试助手的 Web 受限模式并停用，保留会话供复核。

## 待验范围

用户解锁后需要独立测试前台输入，以及本人核对本机授权后由模型完成控件操作。按[电脑操作手册](../13_runbooks/Computer-Use.md)重新核对窗口归属和实时状态，以回读和截图验证结果。[此前隔离程序的成功操作](2026-12-16-PuddingStudio电脑操作验收.md)未计入真实聊天通过项。
