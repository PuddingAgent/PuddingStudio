---
title: 2026-12-27 Git 工作树只读盘点
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: active
description: "记录 #449 现场预演的 29 棵工作树和保护原因，没有符合回收条件的目录。"
categories: [docs, reports]
tags: [git, worktree, inventory]
related_docs: [Docs/13_runbooks/Git-worktree.md]
related_files: [Tools/Dev/worktree.py]
slug: reports-worktree-inventory-2026-12-27
draft: false
---

# 2026-12-27 Git 工作树只读盘点

## 提交后复核

19:16:45 至 19:17:10（北京时间）在 `eff162d` 上重复下方预演，退出码 0。**29 棵中保留 15、脏跳过 14、可回收 0、孤儿 0，预计释放 0 B。** 唯一的分类变化是第 18 项 #449 完成提交后由脏转为保留。第 1、6 项 HEAD 更新为 `9b2498d`，分类不变。8 棵已合入的工作树仍全部有改动，未执行现场回收。

## 提交前逐项清单

2026-12-27 19:10:54 至 19:11:15（北京时间），在 #449 分支 `pudding/task/4ebd73fd-c78beb` 提交前执行 `py -B -X utf8 Tools/Dev/worktree.py reclaim --dry-run --sizes --json`，退出码 0。现场 `git worktree list` 与预演均为 29 棵，比任务描述的 49 棵少 20 棵。缺少原始逐项清单，无法判断差额原因，不能把差额计为孤儿或回收成绩。

**可安全回收清单为空，预计可释放 0 B。** 现场没有执行登记、结束使用、移除或剪枝。8 棵 HEAD 已合入的工作树全部有本地改动，交由各自负责人核实。所有目录均未在新工具中登记，不能据时间推定空闲。

| 分类 | 总数 | 已合入 | 未合入 |
|---|---:|---:|---:|
| 活跃或受保护（active） | 14 | 0 | 14 |
| 已合入可回收或已验收可回收（reclaimable） | 0 | 0 | 0 |
| 脏跳过（dirty） | 15 | 8 | 7 |
| 孤儿或检查失败（orphan） | 0 | 0 | 0 |
| 合计 | 29 | 8 | 21 |

合入指 HEAD 是本地 master（`f53dd09`）的祖先或同一提交。分类互斥，脏状态优先，保留项含分离 HEAD。额外保护列只列特殊标记。目录按盘符和可区分的路径尾部标识，避免记录个人绝对路径。完整路径、时间与阻止原因可按[操作手册](../13_runbooks/Git-worktree.md)重新查询。

| 序号 | 目录 | 分支 | HEAD | 已合入 | 分类 | 额外保护 |
|---:|---|---|---|---|---|---|
| 1 | D · `主工作树` | `feat/444-02-file-drawer` | `6a4da47` | 否 | 脏跳过 | 主目录、含子工作树 |
| 2 | C · `chat-context-1212/PuddingAgent` | — | `cf7c70f` | 否 | 保留 | 分离 HEAD |
| 3 | C · `context-budget-spans/PuddingAgent` | — | `2813bf4` | 否 | 脏跳过 | 分离 HEAD |
| 4 | C · `wt447` | `feat/447-agent-folder-tree` | `1706619` | 是 | 脏跳过 | #447 在用 |
| 5 | C · `448` | `feat/448-workspace-settings-popover` | `1706619` | 是 | 脏跳过 | #448 在用 |
| 6 | D · `verify` | — | `6a4da47` | 否 | 保留 | 分离 HEAD |
| 7 | D · `discussion-verbatim` | `fix/task-discussion-verbatim` | `d97d379` | 否 | 保留 | — |
| 8 | D · `fix-model-pool-437-07` | `fix/model-pool-disabled-cli-437-07` | `a4d8ab8` | 否 | 保留 | — |
| 9 | D · `fix-web-qr-login-1227` | `fix/web-qr-login-1227` | `5593aea` | 否 | 保留 | — |
| 10 | D · `merge-444` | `master` | `f53dd09` | 是 | 脏跳过 | 主分支 |
| 11 | D · `owner-turn-status` | `fix/studio-owner-turn-status` | `f7cdcfa` | 否 | 保留 | — |
| 12 | D · `studio-440-intake` | `feat/studio-440-intake` | `d6bc0b0` | 否 | 保留 | — |
| 13 | D · `studio-autoflow-1` | `feat/studio-autoflow-1` | `7af200f` | 否 | 保留 | — |
| 14 | D · `studio-workspace-plan` | `docs/studio-workspace-development` | `efb4c8e` | 否 | 保留 | — |
| 15 | D · `00f096d7-a1-dfa087` | `pudding/task/e93d06c7-00f096` | `04dab84` | 否 | 脏跳过 | — |
| 16 | D · `52f3e4fe-a1-bebd18` | `pudding/task/a5482456-52f3e4` | `f53dd09` | 是 | 脏跳过 | — |
| 17 | D · `010dfa29-a1-c4b0ea` | `pudding/task/4db7aa79-010dfa` | `7a7fe08` | 是 | 脏跳过 | — |
| 18 | D · `c78beb40-a1-3dc7aa` | `pudding/task/4ebd73fd-c78beb` | `04dab84` | 否 | 脏跳过 | 本轮 #449 |
| 19 | D · `b24d0a3d-a1-4f2a47` | `pudding/task/74dece22-b24d0a` | `04dab84` | 否 | 脏跳过 | — |
| 20 | D · `6539011e-a1-402c7c` | `pudding/task/4ebd73fd-653901` | `f53dd09` | 是 | 脏跳过 | — |
| 21 | D · `run-tests-a4-70c4f6` | `pudding/pipe-prun_ca2a6/run-tests-a4-70c4f6` | `ab85099` | 否 | 保留 | 含子工作树 |
| 22 | D · `baseline-5b1bcb1` | — | `5b1bcb1` | 否 | 保留 | 分离 HEAD |
| 23 | D · `collect-issue-a1-beb406` | `pudding/pipe-prun_ce55e/collect-issue-a1-beb406` | `1fc1225` | 否 | 保留 | — |
| 24 | D · `fix-code-a1-8c6be9` | `pudding/pipe-prun_ce55e/fix-code-a1-8c6be9` | `1fc1225` | 否 | 脏跳过 | — |
| 25 | D · `fix-code-a1-0ec0d2` | `pudding/pipe-prun_d80a8/fix-code-a1-0ec0d2` | `138a326` | 否 | 脏跳过 | Git 锁定、Git 操作标记 |
| 26 | D · `collect-issue-a1-bd177d` | `pudding/pipe-prun_f0375/collect-issue-a1-bd177d` | `7a7fe08` | 是 | 脏跳过 | Git 锁定、Git 操作标记 |
| 27 | D · `collect-issue-a1-28add2` | `pudding/pipe-prun_f6613/collect-issue-a1-28add2` | `55fea21` | 是 | 脏跳过 | Git 锁定、Git 操作标记 |
| 28 | D · `collect-issue-a1-2b2cd0` | `pudding/pipe-prun_f7741/collect-issue-a1-2b2cd0` | `ac5418d` | 否 | 保留 | — |
| 29 | D · `fix-code-a1-0a1668` | `pudding/pipe-prun_f7741/fix-code-a1-0a1668` | `7dad5f8` | 否 | 保留 | — |
