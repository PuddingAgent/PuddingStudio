---
title: 主 Chat 回合 Hub 与 DSH 同伴通信验收
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-30
status: active
description: "通过主 Chat 的真实回合、MCP 调用、收件方终态与发送方回信事件验证跨智能体单聊。"
categories: [docs, reports]
tags: [studio, agent-hub, cli]
related_docs: ["Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md","Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md"]
related_files: ["Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs","Source/PuddingWebApiTests/StudioChatHubIntegrationTests.cs","TestScripts/agent-hub/test-s3-main-chat.mjs"]
slug: reports-studio-hub-s3-main-chat
draft: false
---

# 主 Chat 回合 Hub 与 DSH 同伴通信验收

## 本机主 Chat

Guardian 更新 Core 后，在默认工作区使用已有的「DSH 助手测试1」「鲸鲸」和「测试」。探针通过主 Chat 使用的回合受理 API 提交消息，从会话事件读取工具调用和回复。每次只向指定收件人发一条带随机编号的测试私聊。

| 检查 | 观察结果 |
|---|---|
| 发现 | 两次发现回合都调用了 `hub_list_peers`，公开答复同时包含「鲸鲸」与「测试」。 |
| DSH → 测试 | 发送回合 `b2164eb5` 调用 `hub_send_message`。「测试」的主 Chat 受理来信，自己的完成事件返回测试编号。DSH 在下一轮调用 `hub_read_inbox` 读回该编号。 |
| DSH → 鲸鲸 | 发送回合 `39684149` 复用绑定的 DSH 线程。「鲸鲸」的主 Chat 收到一次来信并回复。发送方重新读取事件历史时，对应回信恰有一条。 |
| 越权 | DSH 对已停用的「审批审计员」实际调用发送工具，服务端记录 `Forbidden`。这两轮都没有产生 `cli.peer.sending`。跨账号和跨工作区的拒投在隔离集成测试中验证。 |
| Core 重启 | 最终构建经 Guardian 达到 `healthy`。重启后的回合 `b0c726e7` 记录 `resume`，DSH 调用 `hub_read_inbox` 并返回两位联系人的原始测试编号。该轮问题只提供了联系人名称。 |

## 集成覆盖

- 真实 Node MCP 子进程连接仅当前 Windows 用户可访问的命名管道。端点从操作系统取得连接方 PID 并验证其属于本回合的 Windows Job。测试覆盖同账号进程尚未绑定时拒绝、绑定后允许、回合取消后拒绝。
- 用隔离 DataRoot、SQLite、实际执行租约、回合日志和投递服务验证通讯录、发送、收件和回信。重复发送只创建一个接收方执行命令，重复投递回信只生成一个消息事件。运行中撤销联系人后再次发送被拒绝。
- 内置联系人按工作区引用、启用状态和主会话所有者筛选。CLI 联系人另需当前账号的安装授权。发件、回信和读取均按服务端绑定身份执行。
- 限流窗口覆盖同一对智能体的两个方向并跨越回合；接收方回信经过终态投影，直接投递回发起方会话。用户发起的下一轮可以从 Hub 读取来信或回信。
- 独立验收通过 13 项 Hub、18 项协议适配器、22 项 CLI 运行桥及 11 项 Node 测试。主 Chat 端到端集成用例、6 项主会话解析与被动通知回归通过。Codex 的新建与续接路径验证了逐回合替换 MCP 配置。本次真实模型验收使用 DSH。

## 复跑入口

运行 [主 Chat 验收脚本](../../TestScripts/agent-hub/test-s3-main-chat.mjs) 时，通过标准输入提供本机地址、登录令牌、工作区、发件与收件智能体 ID、第二个预期联系人名称和已停用目标 ID。脚本检查发件与收件智能体的主会话、核对服务端实际调用及编号对应的回复。已存在两位联系人的测试回信时，可用 `--read-existing` 验证重启后的续接和读取。

S4 的任务交接与调度、S5 的反重力 Skill 通道、S6 的治理视图及 Claude Code 真机验收仍在[施工清单](../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
