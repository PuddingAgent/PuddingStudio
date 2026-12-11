---
title: Studio 本机 CLI 智能体接入
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: active
description: "为 Windows 上的 DSH 和 Antigravity CLI 配置 Studio 外部智能体，并说明新增 CLI 驱动的边界。"
categories: [docs, runbooks]
tags: [studio, cli, dsh, antigravity]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Tools/StudioCliAgents/run.mjs, Tools/StudioCliAgents/providers.mjs, TestScripts/test-studio-cli-chat.mjs]
slug: runbooks-studio-local-cli-agents
draft: false
---

# Studio 本机 CLI 智能体接入

在 Studio 的 **Chat → 外部智能体对话** 选中对应联系人即可发送文本。每条消息启动一次独立 CLI 调用；历史消息及终态回复保存在 Studio，刷新后从同一联系人回放。联系人「在线」表示适配器租约有效，模型账号的登录状态由对应 CLI 管理。

## 建立连接

1. 在 CLI 所在的 Windows 用户下安装 Node.js 24 和 PowerShell 7。DSH 使用 DeepSeek Harness 桌面版随包 headless 入口，反重力使用 `agy.exe`。需要账号时在供应商自己的客户端完成登录，反重力可通过 `agy login --status` 确认。
2. 在 Studio 的系统配置中开启外部 API，在「外部 Agent」为各 CLI 单独签发连接，记下所在工作区、Agent ID、AK 与一次性显示的 SK。
3. 在仓库根目录运行下列命令。凭据窗口的用户名填 AK，密码填 SK。将示例中的地址、工作区和 Agent ID 替换为签发值。

```powershell
$credential = Get-Credential -Message 'Studio 外部 Agent：用户名填 AK，密码填 SK'
$profilePath = ./Tools/StudioCliAgents/Save-Connection.ps1 -Provider dsh -BaseUrl http://127.0.0.1 -WorkspaceId default -AgentId '<AgentId>' -Credential $credential -ProviderOptions @{useDesktopAccount=$true}
node ./Tools/StudioCliAgents/run.mjs $profilePath
```

DSH 的 `useDesktopAccount` 为本次 headless 进程启用 DSH 自带的 `credentials`、`authorization` 和 `deepseek-account` 服务，选择 `deepseek-account / deepseek-flash`。账号凭据通过 DSH 自己的服务取得。使用已配置的 headless 路由时，省略 `-ProviderOptions`。反重力用自己签发的凭据和 `-Provider antigravity` 保存另一份连接。配置保存在 `%LOCALAPPDATA%\PuddingStudio\cli-agents\connections`，SK 以当前用户的 DPAPI 加密。

每份配置运行一个进程。前台运行时按 Ctrl+C 释放租约，重启时将同一份配置路径交给 `run.mjs`。强制结束后，旧租约过期前新进程会等待重连。更换 Windows 用户时需在新用户下重新配置。

## 收件及回放

适配器用于 Studio 用户发给该联系人的私聊。两个 CLI 都接收标准输入。DSH 读取 headless 最终文本；反重力从 NDJSON 中选取成功的 `result.response`。[反重力 headless 协议](https://antigravity.google/docs/cli/headless/)

游标和待交付回执保存在当前用户的 SQLite 中，按 Studio 地址、工作区和 Agent 身份隔离。CLI 启动前写入消息 ID，取得答复后先落盘，再按同一消息 ID 提交。回执已保存而网络断开时会重新投递已有结果；进程在模型执行中退出时，该条消息报告 `cli.interrupted`。遇到 `cli.auth_required`，在对应 CLI 完成登录或配置模型路由后，重新发送一条消息。

## 接入新的 CLI

在[驱动注册表](../../Tools/StudioCliAgents/providers.mjs)添加一个驱动工厂，声明可执行文件和固定参数。按需提供 `encode(text)` 生成标准输入，`readReply(stdout)` 提取唯一的公开最终答复。遇到供应商错误或空回复时应报告失败。消息文本通过管道传入进程，不拼接 shell 命令。供应商专用配置从 `-ProviderOptions` 传入。[组件代码地图](../../Tools/StudioCliAgents/code_map.md)

租约、持久化和回执由[共用收件器](../../Tools/StudioCliAgents/worker.mjs)处理。先用 `node --test TestScripts/test-studio-cli-agents.mjs` 验证驱动，再在 Studio 给真实 CLI 发送随机校验码，确认终态回复及刷新回放。[浏览器验收脚本](../../TestScripts/test-studio-cli-chat.mjs)通过标准输入接收 JSON，字段为 `baseUrl`、`workspaceId`、`token` 和显式选定的 `agents` 数组（每项含 `name` 和 `agentId`）。脚本会向选中的本机联系人实际发消息。
