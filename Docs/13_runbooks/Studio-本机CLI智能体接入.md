---
title: Studio 本机 CLI 智能体接入
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-30
status: active
description: "在 Windows 将 Codex、DSH 和反重力安装绑定到 Studio 主 Chat，配置工具授权、进程托管和回执恢复。"
categories: [docs, runbooks]
tags: [studio, cli, dsh, antigravity]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs, Tools/StudioCliAgents/hosted-turn.mjs, Tools/StudioCliAgents/run.mjs, TestScripts/test-core-cli-chat.py]
slug: runbooks-studio-local-cli-agents
draft: false
---

# Studio 本机 CLI 智能体接入

## 与其他本机智能体单聊

在托管 CLI 的主 Chat 输入「列出我能私聊的智能体」，或「给使用 Codex 的同事发一条消息，问它当前任务的状态」。同一工作区、同一账号授权且已启用的联系人可直接收信。若有多个同类工具，用通讯录里的联系人名称指定收件人。

发送回执显示收件人和实际发出的正文。对方在自己的主 Chat 执行，本轮回复到达后会作为一条带发送人身份的消息回到发起方主 Chat，刷新可回放。在发起方询问「复述最近收到的同事回复」可核对它读到的内容。每轮可发出一条单聊，来信产生的回合只答复原发送者。Claude Code 驱动接入仍待完成。[三种 CLI 的实机验收](../../TestScripts/test-studio-cli-peers.mjs)

## Core 托管的主 Chat

从主 Chat 左栏选择「新建智能体」→「外部 CLI 工具」。Studio 扫描运行 Core 的电脑，展示本机 DSH、Codex、反重力和 Claude Code 的安装状态及可读取的版本。安装新工具后点击「重新扫描」。Claude Code 当前仅提供检测。

管理员选择标有「本机已安装 · 创建时启用」的工具，保留自动填写的名称与职责，点击「创建并开始对话」即可。获授权的成员可以直接使用自己的已启用安装。安装授权只在当前工作区和账号内生效，按需授权文件位于 `<DataRoot>/config/studio-cli-grants/`，创建失败时会撤回本次新增的授权。

管理员也可以通过 `<DataRoot>/config/studio-cli.json` 预先为指定账号授权，或设置自定义路径和允许申请的工具。以下示例中的 ID 和绝对路径需替换为本机值。

```json
[
  { "workspaceId": "example", "installationId": "codex-desk", "displayName": "本机 Codex", "actorId": "operator", "driver": "codex",
    "executable": "C:/Tools/Codex/codex.exe", "node": "C:/Program Files/nodejs/node.exe", "tools": ["studio_turn_context"] },
  { "workspaceId": "example", "installationId": "dsh-desk", "displayName": "本机 DSH", "actorId": "operator", "driver": "dsh", "desktopAccount": true },
  { "workspaceId": "example", "installationId": "agy-desk", "displayName": "本机反重力", "actorId": "operator", "driver": "antigravity" }
]
```

内置智能体和外部 CLI 可以选用同一角色模板。保存后两者都出现在工作区通讯录，从来源标记和模型名可以区分，各有独立主会话。

同一个安装可以供获授权用户创建多个智能体。保留安装 ID，在 CLI 自己的账号存储中更新凭据，原智能体及主会话可以继续使用。旧配置中的 `agentId` 会继续路由原智能体，同时作为该安装的默认 ID。Core 在创建、受理回合和启动驱动时检查绑定。

从上述智能体的主 Chat 发消息。三种驱动均按单轮执行，历史从 Studio 账本回放。工作进程就绪后才接收用户文本，回合结束立即回收；Core 退出时 Windows Job Object 回收整棵进程树。DSH 和反重力使用各自的本机安装及登录状态。Node.js 需支持内置 SQLite，默认使用 Program Files 下的 Node.js。Core 应使用能正常运行这三个客户端的 Windows 账号。

工具授权默认为空。Codex 可以显式获准申请 `studio_turn_context` 或 `studio_save_note`。前者只返回当前执行身份及 Task ID。后者要求工作区目录是已有提交的 Git 仓库，每次运行分配独立 Worktree；批准后写入该 Worktree 根目录，由 Core 生成文件名。只有发起回合的用户可在该会话允许一次或拒绝，45 秒后申请过期。带有已批准笔记的 Worktree 保留在 `<DataRoot>/runtime/cli-work`。

### Codex 同伴轮原生工具三条红线护栏（2026-12-18）

经 `codex-cli 0.165.0` 实机验证，当 `codex app-server` 同时配置 `sandbox: 'danger-full-access'` 与 `approvalPolicy: 'on-request'` 时，`turn_context` 的 `permission_profile` 为 `disabled`，Codex 不会发起任何 `requestApproval` 回调；同时 `item/fileChange/requestApproval` 载荷仅含 `itemId` / `threadId` / `turnId`（不含 `path` 或 `filePath`），目标文件路径实际位于前置 `item/started`（`item.type === 'fileChange'`）与 `item/fileChange/patchUpdated` 的 `changes[].path` / `kind.move_path` 中。

为在不改写本机 `~/.codex/config.toml` / `hooks.json` 且不回退到 `workspace-write` 沙箱的前提下保住 Pudding 三条安全红线（敏感凭据写 / 破坏性命令 / 系统关键目录写），托管层 `Tools/StudioCliAgents/codex-turn.mjs` 与 `StudioCliApprovals.EvaluateNativeToolGuardrail` 按以下契约执行：

1. **同伴委派原生工具 + `full`/`fullTemporary`**：下发 `sandbox: 'danger-full-access'` 与 `approvalPolicy: 'untrusted'`。Codex 仍享有无沙箱的跨目录工程能力，但每次 `fileChange`（`apply_patch`）与 `commandExecution` 均会触发审批回调进入 Core 护栏。
2. **多源目标路径提取与逐项校验**：`codex-turn.mjs` 跟踪每个 `fileChange` 的 `item/started` 与 `item/fileChange/patchUpdated` 变更列表，并兼容旧协议 `fileChanges`、`path` / `filePath` / `grantRoot` 及 patch 文本头解析；多文件 patch 逐一送检，任一目标命中红线即整批返回 `{ decision: 'decline' }`。
3. **缺路径 fail-closed**：在非用户 YOLO 轮（`!isFull || isDelegation`）下，`category == "write"` 若未能解析目标路径，Core 护栏直接拒绝，防止空路径绕过系统目录与凭据检查。
4. **未采用 Codex `PreToolUse` Hook 的原因**：Codex 0.165.0 虽支持 `preToolUse` Hook，但依赖持久化本机 Hook 信任或 `~/.codex` 配置；采用 `app-server` 原生 `approvalPolicy: 'untrusted'` 无需改动本机 CLI 配置文件，且审批决策直接落盘至 `cli.tool.decision` 审计账本。

反重力主 Chat 可以列出本条消息明确指定的 Windows 目录，例如「看一下，D:\Project」。保持输入框的「自动审批」即可。PuddingStudio 按当前智能体权限逐次检查只读列目录操作，通过后直接继续输出，无需点击确认。「完全访问」和临时授权沿用智能体设置。每次批准仅限对应调用，不向 CLI 授予持久权限。复合命令、递归查询及其他未开放操作仍会被拒绝。

接着说「我们开始」时，反重力可用原生单文件读取工具逐个申请读取项目文档和源码，也可用 `StartLine`、`EndLine` 指定范围，行号从 1 开始，结束行不得早于起始行。也可在当前消息写明目标文件的完整路径。项目范围取同一账号、同一智能体、同一主会话最近一次审批通过且成功的目录查看请求，用户消息中须有唯一明确的本地目录。每次读取都要重新检查当前智能体的文件读取权限。工作区切换、其他助手的来信和助手生成的路径不能授予新的目录范围。

只读操作通过现有权限与范围检查后直接执行，无需额外调用 Jev。策略要求审批时，沿用平台配置的审批分类器。若反重力在操作被拒后正常结束却没有返回正文，主聊天会在同一会话内补一次纯文字回答，禁止再次批准工具调用。补答仍为空时显示受阻原因与下一步。已有正文、用户取消、服务端报错和其他助手委派的消息均不触发补答。

只支持本机固定磁盘上的常见项目文本文件，例如 Markdown、C# 和 TypeScript。隐藏文件、链接、目录跳转和附带命令的请求不予放行。读取失败时可重新指定文件，或粘贴可公开的内容供分析。排查时在对应回合查看 `cli.tool.decision` 的 `file_read` 结果，记录不包含文件正文。

验收时检查同一回合的 `cli.tool.decision` 事件。自动审批通过时应记录 `mode=auto`、`toolId=list_dir`、`decision=allow_once`，没有人工审批请求。终态前可通过 `message.content.appended` 核对 CLI 发出的公开正文。若客户端仅发出一次正文事件，页面也只更新一次。需要用户单独确认的其他工具仍可在主聊天显示审批卡。

回执按安装修订和受理命令保存在 `<DataRoot>/runtime/cli-receipts`。驱动崩溃触发有限退避，已落盘的答复直接交付，执行结果未知的回合显示待核对。登录失效时请在供应商客户端恢复登录；本机配置访问被拒时检查 Core 运行身份。控制台只接收稳定错误码和公开答复。

可用 `py TestScripts/test-core-cli-chat.py <PuddingAgent.exe> <新的验收目录>` 在独立 DataRoot 中启动 Core，通过 Edge 验证三个真实账号的主 Chat。审批、并发 Git Worktree 与 Core 退出清理使用单独的确定性[集成测试](../../TestScripts/test-core-cli-tools.py)。[运行桥](../../Source/PuddingCliRuntime/code_map.md) · [真实回放测试](../../TestScripts/test-core-cli-chat.mjs)

## 既有外部联系人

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
