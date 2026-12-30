---
title: CLI 原生工具与 PuddingStudio 统一权限打通设计方案
author: hyfree
date: 2026-12-17
last_reviewed: 2026-12-30
status: active
description: "确立「默认宽松、只守边界安全与高危红线」的权限治理原则：解除本机 CLI 智能体（反重力 / Codex / DSH）在启动层被写死 read-only、--sandbox 或禁用 shell_tool 的过度限制，不修改 CLI 本机配置文件，将其原生工具与 PuddingStudio 的运行权限档位（自动审批 / 完全访问=YOLO / 完全访问 5 分钟）统一打通。"
categories: [docs, features]
tags: [pudding-studio, cli, permissions, yolo, codex, antigravity, dsh, firewall]
related_docs:
  - Docs/12_features/Chat智能体新建与编辑快速权限及默认工具初始化设计方案-2026-12-17.md
  - Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md
related_files:
  - Tools/StudioCliAgents/acp-turn.mjs
  - Tools/StudioCliAgents/codex-turn.mjs
  - Tools/StudioCliAgents/providers.mjs
  - Tools/StudioCliAgents/hosted-turn.mjs
  - Source/PuddingCliRuntime/HostedCliProcess.cs
  - Source/PuddingCliRuntime/ExternalToolRuntimeBridge.cs
  - Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs
  - Source/PuddingRuntime/Services/AgentFirewall.cs
  - Source/PuddingPlatformAdmin/src/pages/chat/components/AgentQuickPermissionsSection.tsx
slug: features-cli-native-tools-unified-permissions-2026-12-17
draft: false
---

# CLI 原生工具与 PuddingStudio 统一权限打通设计方案

## 1. 设计目标与核心原则

1. **默认宽松，只守「边界安全」与「高危红线」**：
   - 让内置大模型和本机 CLI 保持相对宽松的执行权限，常规的读取、搜索、工作区内改代码、跑构建与测试等日常工程操作应顺畅放行，避免过度审批打断执行流。
   - PuddingStudio **只负责两道底线**：
     - **边界安全**：工作区/项目路径边界、敏感凭据目录隔离（如 `llm.providers.json`、ControlToken、系统密钥）、跨账号/跨工作区权限边界、同伴委派防越权；
     - **最危险操作拦截**：仅对真正不可逆或高破坏性行为进行拦截与阻止（如大范围删除/格式化、篡改系统关键目录或宿主机基础设施、敏感凭据外泄、危险破坏性命令等）。
2. **工具执行权归还给 CLI 自己**：反重力（Antigravity）、Codex、DSH 各自拥有成熟的原生读写文件、代码搜索、补丁编辑与 Shell 工具，PuddingStudio 不重复造轮子，也不在启动层用硬编码参数把它们的手脚绑死（不再写死 `read-only`、`--sandbox` 或 `features.shell_tool: false`）。
3. **绝不修改本机 CLI 配置文件**：不改写 `~/.codex/config.toml`、`~/.agy/` 或 DSH 本地配置，所有权限策略仅通过托管启动参数与运行时审批回调作用于当前 PuddingStudio 会话。
4. **权限裁决权统一归口 PuddingStudio**：无论内置大模型还是本机 CLI 智能体，统一受同一套 Agent 级配置控制：
   - **运行权限档位**：`自动审批（auto，默认宽松 + 边界与高危拦截）` / `完全访问（full，即 YOLO）` / `完全访问 5 分钟（fullTemporary）`；
   - **4 组能力开关**：`基础只读` / `文件写入` / `网络访问` / `命令执行`。

---

## 2. PuddingStudio 权限档位与各 CLI 驱动映射

| PuddingStudio 运行权限档位 | 统一语义 | 反重力（Antigravity / ACP） | Codex（`codex app-server`） | DSH（DeepSeek Harness） |
|---|---|---|---|---|
| **自动审批（`auto`）** | **默认宽松放行**常规读写、构建与测试；PuddingStudio 仅在越出安全边界或命中高危破坏性操作时拦截阻止 | 不强制 `--sandbox` 锁死；`session/request_permission` 回调转发至 Core `StudioCliApprovals` → `AgentFirewall`，常规工作区内操作宽松放行，越界/高危拦截 | 去掉 `features.shell_tool: false`；`approvalPolicy: 'on-request'` + `sandbox: 'workspace-write'`，`onRequest` 接住审批 RPC 交 Core 校验边界与高危红线后放行 | 不写死 `read-only`；按能力映射宽松的工作区可写模式（后续有双向协议时再接边界/高危回调） |
| **完全访问（`full`）** | **YOLO 模式**：放行 CLI 原生工具，不再以只读/沙箱拦截，留存统一审计记录 | 不传 `--sandbox`；`session/request_permission` 经 Core 校验 `full` 生效后直接返回 `allow_once` 放行 | 去掉 `features.shell_tool: false`；`approvalPolicy: 'never'` + `sandbox: 'danger-full-access'`（原生 YOLO 模式） | 传递 DSH 对应的完全访问 / YOLO 权限模式参数 |
| **完全访问 5 分钟（`fullTemporary`）** | 限时 YOLO，5 分钟到期自动回落 `auto` | 同 `full`，由 Core 在每次回调中实时校验 `IAgentAccessLevelService` 过期时间，到期自动回落 `auto` | 使用 `approvalPolicy: 'on-request'` + `sandbox: 'danger-full-access'`（或按轮次下发），由 Core 回调实时校验过期时间，未过期直接放行、过期即刻回落 `auto` | 限时内按 `full` 下发，到期后下一轮自动回落 `auto` |

---

## 3. 各层改造要点

### 3.1 Core 与桥接层（`PuddingCliRuntime` / `PuddingHost`）
- **`CliLaunch` 透传实时权限策略**：在 [`HostedCliProcess.cs`](../../Source/PuddingCliRuntime/HostedCliProcess.cs) 与 [`StudioCliRuntime.cs`](../../Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs) 中，将当前 Agent 解析后的实时运行模式（`auto` / `full` / `fullTemporary`）与 4 组能力开关（`allowFileWrite`、`allowShellExecution`、`allowNetworkAccess`）下发给托管 worker。
- **扩展 `StudioCliApprovals` 统一裁决**：[`StudioCliRuntime.cs`](../../Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs) 中的 `StudioCliApprovals` 不再仅支持 `list_dir` / `file_read`，而是把 CLI 归一化后的 `file_read`、`list_dir`、`file_write`、`shell_exec`、`web_fetch` 等请求统一送入 `IAgentFirewall.EvaluateAsync(...)`，由同一套防火墙闸门、能力开关、自动审批分类器和审计日志处理。
- **同伴委派（`AgentDelegation`）安全边界**：
  - 默认仍遵循「同伴委派只读优先」（防止多智能体链式提示词注入导致越权改文件或执行命令）；
  - 用户在主对话（`UserChat`）中享有完整的 Agent 权限档位与能力开关（含 YOLO 模式）。

### 3.2 CLI Worker 层（`Tools/StudioCliAgents/`）
- **[`acp-turn.mjs`](../../Tools/StudioCliAgents/acp-turn.mjs)**：
  - 按 Core 下发的权限模式决定是否传 `--sandbox`（`full` / `fullTemporary` 不传 `--sandbox`）；
  - `session/request_permission` 不再对非只读工具一律 `reject_once`，而是识别工具类别（读 / 写 / Shell / 网络）后全部回调 Core `requestTool` 获取裁决结果。
- **[`codex-turn.mjs`](../../Tools/StudioCliAgents/codex-turn.mjs)**：
  - 移除硬编码的 `'features.shell_tool': false`；
  - 按权限模式与能力开关动态计算 `sandbox` 与 `approvalPolicy`（`full` → `danger-full-access` + `never`；`auto` → `workspace-write`/`read-only` + `on-request`）；
  - 在 `onRequest` 中接管 Codex `app-server` 的命令与文件审批 RPC，转发至 Core `requestTool` 并返回对应接受/拒绝响应。
- **[`providers.mjs`](../../Tools/StudioCliAgents/providers.mjs)**：
  - `dsh` 启动参数不再写死 `--permission-mode read-only`，改为根据 Core 下发的权限模式与能力开关动态选择。

### 3.3 前端 Chat 界面统一
- [`AgentQuickPermissionsSection.tsx`](../../Source/PuddingPlatformAdmin/src/pages/chat/components/AgentQuickPermissionsSection.tsx)：本机 CLI 智能体与内置大模型统一展示**运行权限档位（自动审批 / 完全访问[YOLO] / 完全访问 5 分钟）**与 **4 组能力开关**，并保留「同伴委派只读保护」说明与开关，不再割裂两套权限心智。

---

## 4. 实施顺序建议

1. **协议探测**：实测本机已安装的 `codex app-server`、`agy acp`、`dsh` 的实际审批 RPC 方法名、载荷字段与权限模式参数，确认无盲猜字段。
2. **Core 统一裁决扩展**：扩展 `CliLaunch`、`ScopedCliTools` 与 `StudioCliApprovals`，支持写文件 / Shell / 网络请求的 `AgentFirewall` 统一裁决与审计落盘。
3. **分驱动接入**：
   - Phase 1：打通 **Codex**（去掉 `shell_tool: false` + 接入 `on-request` 审批回调 + `full` 映射 YOLO）；
   - Phase 2：打通 **反重力（ACP）**（解除 `--sandbox` 写死 + 扩展 `session/request_permission` 全工具转发）；
   - Phase 3：打通 **DSH** 动态 `--permission-mode` 映射。
4. **前端统一与验收**：同步 Chat 新建/编辑抽屉的 CLI 权限控件，完成自动审批、YOLO 模式、5 分钟临时过期回落与同伴委派边界的实机冒烟验收。
