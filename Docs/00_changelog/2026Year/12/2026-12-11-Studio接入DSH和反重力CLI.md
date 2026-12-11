---
title: Studio 接入 DSH 和反重力 CLI
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: archived
description: "本机 DSH 和反重力通过独立身份连接 Studio，在 Edge 完成真实私聊、回执及刷新回放。"
categories: [docs, changelog]
tags: [studio, cli, dsh, antigravity]
related_docs: [Docs/13_runbooks/Studio-本机CLI智能体接入.md, Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Tools/StudioCliAgents/run.mjs, Tools/StudioCliAgents/providers.mjs, TestScripts/test-studio-cli-agents.mjs, TestScripts/test-studio-cli-chat.mjs]
slug: changelog-studio-dsh-antigravity-adapters
draft: false
---

# Studio 接入 DSH 和反重力 CLI

当前 Studio 的 `default` 工作区增加两个外部智能体联系人「DSH」和「反重力 CLI」。两个本机进程分别持有自己的安装凭据与租约，复用[收件器](../../../../Tools/StudioCliAgents/worker.mjs)和现有 Studio 私聊协议。绑定、DPAPI 凭据、进程启动及后续驱动扩展见[接入手册](../../../13_runbooks/Studio-本机CLI智能体接入.md)。

| 联系人 | 本机执行入口 | 在 Studio 的实测 |
|---|---|---|
| DSH | DeepSeek Harness 0.2.2-rc.5，使用 headless 和本机账号的 `deepseek-flash` | 从 Chat 发送随机校验码，真实 CLI 回答匹配；刷新后原消息和回复各一条 |
| 反重力 CLI | Antigravity CLI 1.5.28，经标准输入发送单条 NDJSON 消息并提取成功终态 | 从自己的 Chat 联系人完成独立往返；刷新后原消息和回复各一条 |

DSH 首次使用默认 API 路由时报告缺少凭据。切到桌面账号路由后发现，headless 配置默认关闭了凭据、授权及账号服务。[专用覆盖层](../../../../Tools/StudioCliAgents/dsh-account.yml)在该 CLI 子进程中启用这三项，由 DSH 使用已有账号完成推理。反重力使用其本机登录态。试接期间产生的失败回执保留在各自的测试对话中。

[组件测试](../../../../TestScripts/test-studio-cli-agents.mjs)共 7 项通过，覆盖文本安全传递、终态解析、登录错误、超时、断线后的回执重投、进程中断、单实例及长任务续租。[浏览器验收脚本](../../../../TestScripts/test-studio-cli-chat.mjs)在已部署的 Studio 上核对 HTTP 202、消息 ID、终态答复和刷新回放。各条消息是独立 CLI 调用。Claude Code 和 Codex 常驻适配仍在[四阶段待办](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)中。
