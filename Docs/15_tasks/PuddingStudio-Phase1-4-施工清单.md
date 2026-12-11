---
title: PuddingStudio Phase 1～4 施工清单
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: active
description: "跟踪 PuddingStudio 四阶段施工依赖、可独立交付的功能与验收条件。"
categories: [docs, tasks]
tags: [studio, chat, workflow, eventing]
related_docs: [Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md, Docs/12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md]
related_files: []
slug: tasks-pudding-studio-phases-1-4
draft: false
---

# PuddingStudio Phase 1～4 施工清单

按[产品路线图](../12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md)执行。勾选表示对应验收已完成，提交与部署证据记入[修改日志](../00_changelog/README.md)。

## Phase 1 · 品牌与外部智能体

- [x] 在当前工作区创建内置或模板智能体，进入对应主会话；刷新后核对实例、模板参数与会话绑定。[创建验收](../00_changelog/2026Year/12/2026-12-11-快捷创建后绑定智能体主会话.md)
- [x] 核对新旧远程的默认分支与提交后切换本地 origin，验证新地址可读。
- [x] 对齐桌面窗口、托盘、Web 工作台、登录页和中英文 README 的产品名；核对已部署的原生窗口、程序集及浏览器入口。[部署验收](../00_changelog/2026Year/12/2026-12-11-Studio部署与本机客户端验收.md)
- [ ] 补齐快捷创建高级配置与预设角色覆盖；验证模板默认、显式覆盖以及创建后继续编辑。
- [x] 接通已注册适配器的原生文本对话。验证工作区、用户和安装身份隔离，消息持久化、离线排队、重连回复及重复回调。
- [x] 在隔离工作区从 Studio 发消息给真实本机 Codex CLI，核对适配器收件箱、模型回复、终态回执和刷新回放。[客户端验收](../00_changelog/2026Year/12/2026-12-11-Studio部署与本机客户端验收.md)
- [ ] 将 Codex 测试连接交付为可长期运行的适配器，验收连续会话、公开进度、取消和人工审批。
- [x] 交付可扩展的本机 CLI 适配器，共用收件、租约与回执恢复。新增单轮 CLI 通过驱动声明启动参数、输入格式与最终回复解析。[接入手册](../13_runbooks/Studio-本机CLI智能体接入.md)
- [x] DSH 接入当前 Studio 的 `default` 工作区，使用本机 DeepSeek 账号完成真实消息往返和刷新回放。[验收记录](../00_changelog/2026Year/12/2026-12-11-Studio接入DSH和反重力CLI.md)
- [x] 反重力 CLI 接入同一工作区，经独立联系人完成真实消息往返和刷新回放。[验收记录](../00_changelog/2026Year/12/2026-12-11-Studio接入DSH和反重力CLI.md)
- [ ] 接入 Claude Code 并验证真实回复及刷新回放。

## Phase 2 · 任务、事件与协作

- [x] 给任务表格加入标题、优先级和日期排序，可隐藏或恢复列；重开保留用户选择。
- [ ] 交付 Task 表格、看板和详情联动；按状态、负责人和关联 Workflow 筛选，验证批量操作、拖拽、阻塞与刷新。
- [ ] 在现有事务性 outbox 和订阅器上打通事件到 Agent Inbox、Workflow 的持久化投递；验证重试、死信、重启与因果 ID 去重。
- [ ] 接入 Webhook、Home Assistant、邮件与内部事件；重复发送同一来源事件应仅触发一次业务动作。
- [ ] 联动 Chat 通讯录、任务派发卡片与右侧协作视图；在一次真实任务中查看成员、执行树、成本与 Worktree，并插话或接管。

## Phase 3 · Auto-Dream

- [x] 通过 `subconscious_trigger` 在当前工作区只读预览候选书目、操作和合并来源，核对空执行计数及越界拒绝。
- [ ] 通过 Phase 2 事件队列消费会话切换与压缩；同一会话窗口重复投递、进程重启后仅整理一次。
- [ ] 将整理子代理限定为会话只读及记忆工具；验证许可操作及越权拒绝。
- [ ] 交付状态、活动摘要、候选 Diff 和 Dry-Run；核对试运行前后记忆版本。
- [ ] 支持按条目应用与撤销记忆变更；对并发人工修改显示冲突并保留新版本。

## Phase 4 · 可组合 Workflow

- [x] 独立 DSL 验证、SQLite 端口路由、回环及目录接入 Studio。[M2 验收](../00_changelog/2026Year/12/2026-12-11-Workflow端口路由与Studio目录接入.md)
- [x] 提供节点级 SSE 接口、当前 attempt 快照、持久化生命周期事件和游标续传，验证过期游标、终态关闭及访问隔离。
- [ ] 接通运行中工具事件、公开活动摘要和监控前端；验证真人续聊与重试按 attempt 绑定实际子会话。[M3 规约](../12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md)
- [ ] 交付编辑与运行共用画布，核对 Follow、交接包、回环轮次、分屏监控及窄屏操作。[M4 规约](../12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md)
- [ ] 实现固定修订的父子调用，校验输入、输出、超时、预算继承和嵌套深度；验证恢复后不会重复启动子运行。
- [ ] 接通主代理函数式生成、静态验证、一次性 Workflow 和代码与画布往返；按授权运行并回放同一修订。
- [ ] 将并行分支绑定独立 Worktree，按回合生成 Checkpoint，验证差异、回滚和父子运行关联。
