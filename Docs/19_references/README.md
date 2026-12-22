---
title: 外部开源参考项目索引
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: active
description: "记录 Pudding Agent 关注与对照研究的外部开源参考项目清单、核心特性、参考方向及已有研究文档索引。"
categories: [docs, references]
tags: [references, open-source, readme, t3code, orca]
related_docs:
  - Docs/README.md
  - Docs/19_references/openhanako/README.md
  - Docs/19_references/deepseek-reference-architecture-master-plan-2026-08-14.md
  - Docs/19_references/deepseek-harness-goal-mode-解剖-2026-11-01.md
  - Docs/19_references/deepseek-chat-demo-源码对照与改进优先级-2026-11-15.md
  - Docs/19_references/动态图解-DeepSeek-Super-agent架构-2026-11-01.md
related_files: []
slug: references-readme-index
draft: false
---

# 外部开源参考项目索引

> 本目录用于存放外部开源项目的架构对照、源码解剖与评估文档。
> 第三方参考源码仓库统一放在 `external/references/<name>` 并以 git submodule 管理（禁止修改子仓库内容）。

## 参考开源项目清单

| 项目 | 仓库 | 备注 / 规模 | 定位与核心特性 | 对 Pudding 的参考方向 | 状态 |
|------|------|-------------|----------------|----------------------|------|
| **t3code** | [pingdotgg/t3code](https://github.com/pingdotgg/t3code) | 95.9k | 开源 AI 编程 Agent 控制平面（Web GUI + 桌面应用），本地运行并统一监控/管理 Claude Code、Codex、OpenCode、Pi 及 ACP 兼容 Agent；采用 TypeScript（`apps/server` + 客户端/桌面端），支持基于隐藏 Git ref 的每轮 Checkpoint 与 Diff/回滚。 | 控制平面 UI 与前后端分离形态、ACP 协议兼容、回合级 Git Checkpoint 与状态恢复。 | 已收录 / 待深研 |
| **Orca** | [stablyai/orca](https://github.com/stablyai/orca) | 173k | Stably AI 开源的跨平台多 Agent 编排器与 IDE（MIT），支持跨多个 Git 仓库与 Worktree 并行调度和管理多套 CLI 编程 Agent，提供桌面端（Windows/macOS/Linux）及移动端伴侣监控与引导。 | 多 Agent 并行编排与 Git Worktree 隔离、多仓库工作台交互、远程状态监控与干预。 | 已收录 / 待深研 |
| **OpenHanako** | [liliMozi/openhanako](https://github.com/liliMozi/openhanako) | — | 个人 AI Agent 平台（Electron + Node.js Daemon + CLI），具备四层记忆编译管道、Fingerprint 防抖、CheckpointStore、PathGuard/OS 沙箱与两级插件热插拔。 | 双进程保活、渐进式记忆编译、文件检查点、Deferred Result 与插件权限模型。 | [已有评估](openhanako/README.md) |
| **DeepSeek Harness / Super-agent** | [deepseek-ai/dsh-superagent-prototype](https://github.com/deepseek-ai/dsh-superagent-prototype) | — | 常驻事件驱动 Agent 原型与 Harness 体系：双层架构、事件驱动、异步多信道交互、存算分离、外部 Watchdog、Goal 生命周期与插件/Hook/事件契约。 | 插件/Hook/事件架构、工具系统对齐、消息卡片设计、Goal 模式与常驻运行模型。 | 已有系列研究（见下） |

## 已有专题研究文档

### DeepSeek Harness 系列

- [DeepSeek 参考架构总规划](deepseek-reference-architecture-master-plan-2026-08-14.md)
- [动态图解：DeepSeek Super-agent 架构](动态图解-DeepSeek-Super-agent架构-2026-11-01.md)
- [DeepSeek Harness Goal Mode 解剖](deepseek-harness-goal-mode-解剖-2026-11-01.md)
- [DeepSeek Chat Demo 源码对照与改进优先级](deepseek-chat-demo-源码对照与改进优先级-2026-11-15.md)
- [`deepseek_harness/`](deepseek_harness/) 目录下的插件/Hook/事件、工具系统与消息卡片专项对照文档

### OpenHanako

- [OpenHanako 项目评估](openhanako/README.md)

> 所参考开源项目的统一鸣谢见仓库根目录的 [`thanks.md`](../../thanks.md)。
