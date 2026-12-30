---
title: PuddingStudio Windows x64 发布包首次启动验收
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-30
status: active
description: "在仓库外解压 Release ZIP，验证无共享 .NET 框架、空数据目录、首个管理员、首轮对话、重启和退出。"
categories: [docs, reports]
tags: [desktop, packaging, bootstrap, guardian]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-12-Desktop自包含发布与首启检查.md, Docs/00_changelog/2026Year/12/2026-12-12-首次初始化模型的上下文窗口.md, Docs/13_runbooks/Desktop-Guardian.md]
related_files: [Source/PuddingDesktop/PuddingDesktop.csproj, Source/PuddingDesktop/MainWindow.xaml.cs, Source/PuddingPlatform.Api/Controllers/Api/BootstrapApiController.cs, Source/PuddingWebApiTests/BootstrapApiControllerTests.cs]
slug: puddingstudio-clean-data-release-2026-12-12
draft: false
---

# PuddingStudio Windows x64 发布包首次启动验收

**结论为有条件通过。** 在安装了 WebView2 的 Windows 11 x64 上，隔离系统共享 .NET 框架后，ZIP 可在仓库外解压启动。新建账号、配置模型、首轮对话与重新登录后读取历史均通过。没有验证全新 Windows 镜像、缺少 WebView2 的机器或真实云端模型。

## 用户首次启动

1. 完整解压 ZIP 到本机可写目录，双击 PuddingDesktop.exe。保留同级子目录。
2. 打开「启动设置」，选择已存在、可写的空文件夹。没有 D 盘时可自行选择其他位置。Core 可执行文件留空。
3. 保存后从「运行中心」选择「退出 PuddingStudio」，再双击打开。默认关闭窗口会收进托盘。首次设置数据目录后，在本次进程内点「启动」会提示重开。
4. 通过系统初始化向导创建管理员、配置模型并确认默认工作空间。跳过模型可以浏览工作台，开始对话前还需配置模型并绑定助手。新建模型的窗口初值为 65,536，需根据实际服务商限制调整。

## 构建与隔离

| 项目 | 实测 |
|---|---|
| 构建来源 | 干净提交 5dce488a06a67de9c6c0d0e30818cdac16129d54。GM 子模块 ae0ca442。未纳入主工作区的其他未提交修改 |
| 构建 | pnpm 冻结依赖安装、生产构建与聊天体积检查通过。使用 .NET SDK 10.0.401 先还原，再串行发布 Desktop Release win-x64，显式设 SelfContained=true。发布日志出现 237 行编译警告，错误 0 |
| 候选包 | PuddingStudio-win-x64-5dce488.zip，506,875,521 字节。去除 PDB 和 source map，仓库外中文及空格路径解压 2,699 个文件，共 963,682,912 字节，逐文件 SHA-256 与发布目录一致 |
| ZIP SHA-256 | `AE66636700D31BBA6AA4D9E8C9A2A1B1B51E93AA6A8DB9AB97179CE3D2A9B6AE` |
| 运行环境 | Windows 11 专业版 26300，普通权限。产品子进程仅继承必要系统变量，PATH 仅保留 Windows、System32。进程级 DOTNET_ROOT 及 DOTNET_ROOT_X64 指向仅有 hostfxr 的目录，关闭多级查找。程序未发现源码仓库 |
| 本地运行时 | 五个入口版本一致，均有 .NET 10.0.12 及本地运行时文件。Desktop、Core、Guardian 和 ExitObserver 实际加载各自目录的 coreclr.dll。Worker 仅做入口和静态文件检查 |
| 边界 | 本机已有 WebView2 和开发工具。没有使用 Windows 沙箱或独立虚拟机。浏览器自动化使用机器上的 Edge 驱动隔离的 Web 页面，桌面端另检查 WebView2 加载。未切换用户的桌面版本、未替换用户数据、未对外发布 |

## 验收记录

- 初始复现使用 b9de351。原配置强制子进程按框架依赖方式发布。模拟无共享框架时，Core 和 Guardian 退出码均为 -2147450730。修复见[子进程自包含发布](../00_changelog/2026Year/12/2026-12-12-Desktop自包含发布与首启检查.md)。
- 空 DesktopHome 与空数据目录的原生界面检查使用修复后的第一份候选。显示「打开启动设置」，保存目录、完整退出、重新打开后，WebView2 显示系统初始化向导。为隔离本机常驻服务，重开前给测试副本指定了三个空闲端口。
- 初始向导登记 8,192 的窗口导致首条消息估计输入 9,622 超出可用 5,120。修复见[模型初始上下文](../00_changelog/2026Year/12/2026-12-12-首次初始化模型的上下文窗口.md)。MSTest 定向回归从 1 项失败转为 1 项通过，提交检查复跑 1 项通过。一次隔离 VSTest 运行因 testhost 无法访问父进程中止，指定 dotnet 主机复跑通过。

### 最终 ZIP

| 验证项 | 方法与结果 |
|---|---|
| 完全空的 Data | 单独用测试父进程按 DesktopChild 协议启动包内 Core，只传数据路径、父进程和隔离端口。目录初始 0 个文件。自动创建系统、模型和安全配置、平台库、记忆库与初始化状态文件。就绪 200，需初始化，用户数 0。跳过模型、完成向导后 Initialized 为 true。测试父进程退出后 Core 回收并释放数据锁 |
| 桌面端启动 | 新 DesktopHome 只指定 Data 路径，Data 只预置 Core、桌面管理和 Guardian 三个端口，不预建用户、数据库、密钥、模型或浏览器缓存。从初次 Shell 启动至 WorkbenchReady 约 9.3 秒。就绪接口 HTTP 200，Guardian 达到 healthy |
| 初始化与登录 | Edge 新会话从首页进入四步向导，提交返回 200，默认工作空间、默认助手可见。重新进入后初始化接口返回 403，点击「进入工作台」登录成功。前端徽标 v6.48.2 · 5dce488 · 2026-12-12 16:29 |
| 首轮聊天 | 助手通过本机 OpenAI 兼容模拟服务完成 1 次流式请求，前端显示约定回复，Core 记录 1 轮、0 次工具调用。未使用任何真实模型密钥 |
| 重启和持久化 | Guardian 请求 612c15a094a241e79fe1651f2817a646 经稳定观察后 healthy。Guardian PID 55568 保持，Desktop 从 19892 变为 66208，Core 从 52860 变为 46016。用全新浏览器会话登录后仍有原始问答，模拟模型服务已停止，未再次请求回复 |
| 主动退出 | 请求 adbdbd28b6434fe9be64a7900df1063c 最终 exited。测试副本全部进程退出，目录租约可独占获取，三条监听端口全部释放。原有四个产品进程仍在运行 |

## 对用户有影响的限制

- 默认要求先有可写数据目录。首次界面测试中输入新端口后直接保存，磁盘仍为原值。复测被 Windows 网络访问提示遮挡，尚未确认鼠标操作下能否稳定复现。端口冲突场景需核实保存后的值。
- Core 监听所有 IPv4 接口，测试时 Windows 弹出网络访问提示。未授权网络访问、未修改防火墙。主程序未签名，未验证下载后的系统信誉提示、安装程序和卸载。
- 跳过模型后默认助手没有绑定模型，上下文状态接口返回 409。随包模型配置以注释开头，余额采样器报告 JSON 解析警告。没有配置向量模型时，后台消息索引曾报错，不能据此宣称向量检索可用。
- 完成消息后请求 `/assets/sounds/notification.mp3` 返回 404。通知音资源缺失，文字回复可见。

守护命令与观察期口径见 [Desktop Guardian 运行手册](../13_runbooks/Desktop-Guardian.md)。
