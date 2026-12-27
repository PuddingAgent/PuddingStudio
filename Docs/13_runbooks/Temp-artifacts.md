---
title: 临时编译产物登记与回收
author: hyfree
date: 2026-12-27
last_reviewed: 2026-12-27
status: active
description: "按工作树登记临时输出目录，核对任务状态和文件锁后回收。"
categories: [docs, runbooks]
tags: [artifacts, cleanup, git]
related_docs: [Docs/13_runbooks/Git-worktree.md]
related_files: [Tools/Dev/temp_artifacts.py, Tools/Dev/artifact_handles.py, Tools/Dev/artifact_inventory.py, TestScripts/test-temp-artifacts.py]
slug: runbooks-temp-artifacts
draft: false
---

# 临时编译产物登记与回收

在本仓工作树根目录使用 Python 3.10+ 和 Git 运行[工具](../../Tools/Dev/temp_artifacts.py)。输出为 JSON。登记和回收仅针对当前工作树。删除依赖 Windows 独占句柄。整棵工作树的释放见 [Git 工作树手册](Git-worktree.md)。

## 盘点和预警

~~~powershell
$gc = 'Tools/Dev/temp_artifacts.py'
py -X utf8 $gc scan --top 20
py -X utf8 $gc list
py -X utf8 $gc guard --min-free-gib 60
py -X utf8 $gc reclaim --dry-run
~~~

- `scan` 遍历同一 Git 仓库的已登记工作树，按目录列出 .work 下的任务、temp 下的旧输出（build、artifacts 再分一层）、根目录及 Source、Tests、Samples、Tools、TestScripts 下的 bin、obj、node_modules、artifacts。用 `--top 0` 查看全部。只读取元数据，跳过链接、重解析点和嵌套工作树，后者另计。issues 记录读取失败。逻辑字节可能重复计算硬链接。
- `guard` 检查当前工作树所在卷，默认下限 60 GiB。低于下限返回 2 并警告，列出当前工作树的预演结果。可在构建前调用，正常为 0，检查出错为 1。不会安排后台任务。
- `reclaim` 默认预演。results 逐项列出 candidate 或 skipped 和原因，total_bytes 合计候选目录。执行时只合计成功 removed 的目录。实际释放量还受压缩和分配单元影响。

## 在构建脚本中登记

先用 register 创建全新目录，成功后将可再生输出写入返回的 path。每次构建使用新的 run。任务和运行标识只用英文字母、数字、下划线和短横线，以字母或数字开头。原有目录不能接管。

~~~powershell
$owner = @('--agent','dev-a','--task','T500','--run','build-01')
py -X utf8 $gc register @owner --purpose '中间编译缓存' --ttl-hours 168 --deletable
# 仅向 .work/T500/build-01 写入可丢弃的中间文件
# 负责人确认所有读写者都已结束后再执行
py -X utf8 $gc finish @owner
py -X utf8 $gc reclaim --task T500 --run build-01 --dry-run
~~~

生产者必须显式接入。请将用户文件、数据库、日志、凭据和唯一副本存放在托管目录以外。只允许 .dll、.pdb、.obj、.lib、.exp、.tmp、.cache、.bin、.ilk 文件。未知格式、点开头的文件、数据库或日志标记、链接和硬链接会阻止封存或回收。

Git 当前工作树管理目录内的 `pudding-temp-artifacts.json` 使用 schema 1，含 root 和 entries 数组。每项保存 path、目录 identity、agent、task、run、purpose、UTC created 和 expires、bytes、deletable 和 state。创建时大小为 0，finish 时更新大小并记录 finished 和 files 文件身份、大小、时间快照。list 省略内部快照。写操作与工作树工具共享互斥锁，通过同目录临时文件原子替换登记。

| 状态 | 回收条件 |
|---|---|
| active | 一直保留，即使过期。未传 --deletable 的目录永久保留。 |
| released | 负责人执行 finish 停用后，等待从登记起算的 TTL 到期，默认 168 小时。 |
| accepted | 确认任务已验收且无人使用时，在 finish 上加 --accepted，免等 TTL。负责人自行核对看板，工具不联网认证。 |

## 确认后执行

核对预演路径和预计字节后，用 `py -X utf8 $gc reclaim --task T500 --run build-01 --apply` 执行。省略筛选时会检查本工作树的全部登记。显式传入空字符串会报参数错误，避免意外扩大范围。

Git 工作树有改动、正在执行 Git 操作、含受跟踪内容或只读文件、父目录有嵌套仓库、目录身份变化、封存后快照不符或发现嵌套工作树时跳过。Windows 先打开全部文件的独占句柄，再核对快照，按句柄从子项到父目录删除。遇到锁先停止使用者再预演。删除不能整体回滚，执行中发生 I/O 错误要核对剩余内容和登记。旧 temp/build、Guardian 程序包及未登记目录均不在回收范围内。
