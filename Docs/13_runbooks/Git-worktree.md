---
title: Git 工作树登记、复用与安全回收
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: active
description: "在共享一个 Git 仓库的多棵工作树间登记负责人和任务，复用已有目录，先预演再回收。"
categories: [docs, runbooks]
tags: [git, worktree, cleanup]
related_docs: [Docs/14_reports/2026-12-27-worktree-inventory.md]
related_files: [Tools/Dev/worktree.py, TestScripts/test-worktree.py]
slug: runbooks-git-worktree
draft: false
---

# Git 工作树登记、复用与安全回收

在仓库根用 Python 3.10+ 和支持 `git worktree list --porcelain -z` 的 Git 运行[管理工具](../../Tools/Dev/worktree.py)。它只管理当前仓库，没有定时任务，不访问任务看板。分支合入与任务验收是两种独立依据。只有负责人明确结束使用、通过文件检查的工作树才可能回收。

Windows 上如 `python` 指向应用商店，可将下列命令开头的 `python` 换为 `py -X utf8`。重定向 JSON 时建议显式使用 UTF-8。

## 先盘点

```powershell
python Tools/Dev/worktree.py list
python Tools/Dev/worktree.py reclaim --dry-run --sizes --json
```

`list` 和预演都不写登记或刷新 Git 索引。加 `--path` 可精确限定一棵树，省略则枚举 Git 的所有登记。默认输出分类、分支、路径、负责人、合入和脏状态、最近使用时间、原因和估算汇总。`--json` 输出逐树数组，含 `head`、用途 `purpose`、创建时间 `created`、锁、忽略项数等。时间用 UTC。

| 分类 | 操作 |
|---|---|
| `active` | 保留。包括在用、未登记、未合入、保护期内和其他受保护的工作树，按 `reasons` 核对。 |
| `dirty` | 跳过。先由负责人处理已暂存、未暂存、冲突或未跟踪文件。 |
| `orphan` | 路径缺失、指针或登记不一致、检查失败。查 `error`，人工核实，工具不执行 prune。 |
| `reclaimable` | 当前满足条件。仅 `--apply` 会再次核对并尝试移除，成功显示 `removed`。 |

合入用本地 `git merge-base --is-ancestor HEAD refs/heads/master` 判断，不 fetch，不从分支名推断验收。没有本地 master 时为未知。对 squash 合并应核实实际验收。预演汇总只统计可回收目录。`--sizes` 额外估算已合入的干净保留项，主目录和包含其他工作树的父目录除外。估算为普通单链接文件逻辑字节，跳过目录链接和 Windows 重解析点，硬链接、压缩或文件系统分配都会造成差异。空值表示未计量，`size_incomplete` 表示读取失败。

## 新开任务和复用

```powershell
$wt = '..\PuddingAgent-worktrees\issue-500'
python Tools/Dev/worktree.py ensure --agent dev-a --task T500 --branch feat/issue-500 --path $wt --purpose '问题 500'
python Tools/Dev/worktree.py ensure --agent dev-a --task T500
```

先查任务与分支，同一负责人和任务优先复用，返回实际目录。重复调用会更新最后使用时间并恢复在用状态，保留目录里的改动。分支和任务冲突、路径已存在却无对应登记、目录嵌套或不同负责人占用时停止。首次创建需提供上面全部参数，已有本地分支直接检出，新分支从本地 master 创建。

存量目录默认 `unregistered`，即使已合入也保留。只有在核实负责人和任务、确认允许接管后，才能用下列命令登记既有目录。它不覆盖既有归属。

```powershell
python Tools/Dev/worktree.py register --path $wt --agent dev-a --task T500 --purpose '问题 500'
```

这是已有目录的入口。由 `ensure` 创建的工作树已自动登记。同一任务已有登记目录时，`register` 拒绝再次登记，请使用 `ensure` 查找原目录。宿主、流水线或其他工具持有的工作树先由原管理方确认结束和释放，不能凭修改时间接管。登记的 agent 和 task 是协作标识，不提供身份认证。

## 结束使用和回收

负责人确认没有人在编辑、运行构建、宿主或其他任务，且打算保留的成果已经提交后，在目标以外的工作树执行。

```powershell
python Tools/Dev/worktree.py finish --path $wt --agent dev-a --task T500
python Tools/Dev/worktree.py reclaim --dry-run --path $wt --idle-days 2
```

普通 `finish` 记录 `released`，需已合入 master。任务已由验收方通过时，可以在 `finish` 命令加 `--accepted` 记录 `accepted`，允许未合入分支的工作树回收。此标记由操作人核实，工具不会代替验收方做决定。两种方式都绑定结束时的 HEAD 和 Git 活动记录，后续提交或切换需要重新确认。`--idle-days` 为从结束使用起算的完整天数，默认 0，时间到期不会解除在用保护。

核对清单和估算后，使用和预演一致的路径及选项执行。去掉路径可批量处理，重复批量执行会跳过已经移除的工作树。

```powershell
python Tools/Dev/worktree.py reclaim --apply --path $wt --idle-days 2
python Tools/Dev/worktree.py reclaim --dry-run
```

- 只调用无强制参数的 `git worktree remove`。不删分支，不清未跟踪文件，不解锁。已提交内容可以重新检出，随目录移除的忽略文件无法用 Git 恢复。
- 默认连忽略文件也保护。需要回收构建产物时，先检查所有同名目录均可丢弃，再给预演和执行都加 `--include-build-outputs`。仅放行 Git 明确标记为忽略的整个 `node_modules/`、`bin/`、`obj/` 目录。其他忽略项仍阻止回收，包括可能承载运行实例的 `temp/`。
- 预演和执行都会遍历候选目录。子目录里有 `.git` 文件或目录时，标记 `nested-repository` 并保留整棵树，包括忽略目录中的独立仓库。无法完整遍历候选目录时跳过并报告检查失败。
- 主工作树、当前目录所属工作树、检出 master、分离 HEAD、Git 锁定、存在嵌套工作树、Git 操作未完成、索引隐藏条目均保留。主工作树由 Git 清单首项判定，即使主目录切到了功能分支也受保护。
- 所有写操作通过 Git 公共目录的 `pudding-lifecycle.lock` 串行。回收前再次检查目录归属、任务、HEAD 和文件状态。外部编辑器与其他 Git 命令不受此锁约束，执行期间应停止并发写入。异常退出遗留锁时先核实无其他操作，禁止误删 Git 自有锁。
- 登记原子写入每棵链接工作树的 Git 管理目录 `pudding-lifecycle.json`，随该工作树的 Git 登记移除。Windows 创建时间取管理目录创建时间，其他平台取首次登记时间。最近使用时间取登记动作与 HEAD、HEAD 日志时间的较新值，无法反映单纯编辑或阅读。未登记的未知字段保留为空。
- 命令参数错误、Git 失败或发现无法检查的工作树会非零退出。批量操作逐项执行，失败后先重新预演，核对已处理的目录。

## 自检

```powershell
python -B TestScripts/test-worktree.py
```

[安全测试](../../TestScripts/test-worktree.py)在系统临时目录创建独立仓库，只在那里验证真实回收。现场只读样本见[工作树盘点](../14_reports/2026-12-27-worktree-inventory.md)。
