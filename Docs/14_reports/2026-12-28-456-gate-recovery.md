---
title: "#456 送验队列、发起身份与取消后租约核查"
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-30
status: active
description: "四条交付缺少逐卡策略，发起者均为智能体作者。记录恢复条件、拒绝边界与取消后租约回收步骤。"
categories: [docs, reports]
tags: [tasks, gate, authorization, workflow]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-21-HG-3单卡自动验收.md, Docs/08_how_debuge/05-常见症状.md]
related_files: [Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs, Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateQueue.cs, Source/PuddingPlatform/Services/Tasks/TaskGateSettlement.cs, Source/PuddingTaskPolicy/Tasks/TaskGatePolicy.cs, Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateSchema.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskGateWorkerTests.Recovery.cs]
slug: reports-456-gate-recovery
draft: false
---

# #456 送验队列、发起身份与取消后租约核查

**恢复条件**　由维护者先部署经审查的修复，逐卡核准自动验收策略。缺少策略时保留原单，禁止从交付帖构造工作树、镜像、预算或评审身份。#437_06 须先保全工作树并处理旧工作流。本次只在隔离环境运行修复，未修改线上配置或四张受影响卡的运行与租约。

## 基线与证据

基线 `54f2716`。2026-12-28 08:31 左右（北京时间）对平台库用 SQLite `mode=ro` 和 `query_only` 做首次统计，50 条中 46 条已被取代，4 条排队。后续仅以表中四个编号跟踪本次故障。时间列保留数据库 UTC。

| 卡 | 验收编号前缀 | 交付版 | 创建时间 UTC | 额外约束 |
|---|---|---:|---|---|
| #440_01 | aab34c40 | 4 | 12-26 16:28:56 | 无必需工作流计划 |
| #440_02 | 89dd9bbe | 4 | 12-26 16:38:19 | 无必需工作流计划 |
| #440_04 | 9245ba8d | 2 | 12-26 16:45:06 | 无必需工作流计划 |
| #437_06 | ae5122e5 | 3 | 12-27 00:22:54 | 只有第 2 版必需计划 |

四条均为 `Ready` 卡的当前 `post`，交付版相符、无指派，`lease_generation=0`，`lease_owner` 和截止时间为空，`next_attempt_utc=created_at_utc`。按工作区、任务、交付帖编号联查，4/4 发起者等于最新正式智能体帖作者，匹配 `AppUsers.UserId` 的数量为 0。核查不输出正文、账号或凭据。

1. [宿主注册](../../Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Platform.cs) 828–829 行绑定 `TaskGates` 并注册后台服务。[策略](../../Source/PuddingTaskPolicy/Tasks/TaskGatePolicy.cs) 第 12 行默认空。基线 [Worker](../../Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs) 38–44 行只枚举已登记的卡，无匹配就不会走到第 75 行领取。运行目录仅有 appsettings.json，连同数据目录的 system.json 和 security.json 仅检查键名，均未命中 TaskGates。当前 Shell 也无同名环境变量。未读取运行中 Core 的进程环境或内存，不能排除进程专有覆盖。该行为符合[原逐卡授权约定](../00_changelog/2026Year/12/2026-12-21-HG-3单卡自动验收.md)。
2. [Hub](../../Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs) 405–429 行拒绝调用者传身份并注入智能体 ID。[管理命令](../../Source/PuddingPlatform/Services/Tasks/WorkspaceTaskAdminService.cs) 606–610 行传递该身份，[送验入口](../../Source/PuddingPlatform/Services/Tasks/TaskCommandService.cs) 734–743 行将其记作发起者。基线[结算](../../Source/PuddingPlatform/Services/Tasks/TaskGateSettlement.cs) 87–90 行只认有写权限的平台用户。隔离复现中单独补上逐卡策略会进入 `attention:post_author_mismatch`。此项发生在领取后，不能解释从未领取。
3. [队列受理](../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateStore.cs) 51–69 行按当前快照、契约和策略版本去重。换发起者重送相同快照仍返回原编号。若原交付和授权都有效，直接恢复消费。确有新交付时发布新的正式交付帖，由[触发器](../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateSchema.cs) 提升版本、将旧单标为 `superseded` 并清除当前引用。查卡后用最新版本及最新交付帖编号送验。普通留言不会触发换版。

## 恢复与核验

- 新版 [ScanAsync](../../Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs) 经[到期查询](../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateQueue.cs)发现待处理项，按工作区和卡号匹配唯一策略。缺失或重复会告警，不领租约、不跑机检。只读执行查询时空配置也能发现本次四条记录。用内存 SQLite 复建空表验证执行计划，从 `SCAN g` 改为 `SEARCH g USING INDEX ix_gate_pending`。沿用写事务领取、过期接管、工作区限流、执行补收及合入后清理。
- 按[诊断手册](../08_how_debuge/05-常见症状.md)核准每卡的 WorkspaceId、TaskId、AuthorId、干净工作树、完整基线、固定镜像、Checks、独立评审与预算。确认策略一次完整生效，不能先下发缺少身份的半份策略。若项目处于暂停状态，须等负责人恢复后再启用。
- 仅当作者本人是受信常驻 CLI 智能体，且当前绑定账号具有本工作区写权限，才在该卡配置 `PostAgentActorId` 为该账号 ID。它与评审、批准身份分离。机检前和结算事务内均重读身份、最新正式帖与权限。禁用、冻结、已回收、跨工作区、冒名、无写权限均不能走此路径。普通平台用户仍需写权限。未核准或无 CLI 绑定时，应由有写权限的平台用户对真实新交付送验。不得伪造同名用户或改库替换发起者。
- 观察同一编号进入 `review`，如配置人工审批则还须等待批准。结案需 `settled`、当前版回执与任务完成事件。只收到 202 或 `queued` 不能签收。

## #437_06 的停止与恢复

运行 `prun_ca2a698bf9804cf9975` 已取消。第 2 版计划为必需，`fix-code` 已完成、`run-tests` 已取消，各留 1 个独立租约。两处目录均非空，前者未见 .git 标记，后者有 .git 文件。缺标记不能证明改动已保全。本轮仅获准操作 #456，线上 2 个租约未回收。

1. 在 #437_06 单独获准后，先核对原运行、节点、尝试号、工作树路径和所有者，确认无写入并独立备份未提交和未跟踪文件，核验备份可恢复。路径归属不清时暂停。现有[隔离释放](../../Source/PuddingWorkspaceIsolation/WorkspaceIsolationManager.cs) 240–259 行允许强制移除工作树并尝试删除剩余目录，保留 Git 分支不能保护未提交内容。
2. 只清理这一运行时，使用工作区授权的 [POST 取消入口](../../Source/PuddingPlatform.Api/Controllers/Api/TaskPipelineApiController.cs) `/api/workspaces/default/pipelines/runs/prun_ca2a698bf9804cf9975/cancel` 重试。若需停止整卡，查最新版本，核对没有新执行后用 `manage_tasks(action=stop_execution, task_id=<完整卡号>, expected_version=<最新版本>)`。[整卡停止](../../Source/PuddingPlatform/Services/Tasks/TaskCommandService.Stop.cs) 42–100、123–132 行还会处理该卡其他执行，并将非终态卡转为 Blocked。两种入口按范围择一。
3. [取消实现](../../Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs) 619–677 行允许重试已取消运行。确认执行停稳后逐个释放，按节点、尝试、租约比对清空。若仍忙或目录占用，保留现场、解除占用后重试。不直接清库。复查运行仍为 Cancelled、两节点租约为空、工作树已移除、保留分支及备份可用。
4. 清租约不能满足[当前版工作流要求](../../Source/PuddingPlatform.Persistence/Services/Pipelines/TaskWorkflowSchema.cs) 69–90、126–133 行。若需重做，按状态恢复卡片，在真实交付更新后确认旧验收已失效，[启动检查](../../Source/PuddingPlatform.Persistence/Services/Pipelines/TaskStartCommand.cs) 58–70 行仍会拦截持有当前验收的卡。按最新版本启动必需工作流，确认计划、运行和 `task_workflow_ready` 对齐同版，再完成该版验收。工作流通过后另发正式交付会再次换版。

## 隔离验证

[回归测试](../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskGateWorkerTests.Recovery.cs) 使用临时 Git 工作树、文件 SQLite、真实队列及评审作业存储，CLI 清单、机检输出和评审模型使用替身。测试将下一次尝试时间提前以避免睡眠，所有状态转换均走服务。未连接实际 Docker、在线评审或产品生命周期。

- 空策略和重复策略下租约代数保持 0，补齐策略后同一编号同一版 `queued → review → settled`，生成一个评审作业及完成回执。重复提交不换号，新正式交付才换版。
- 12 个拒绝样例均未触发机检或创建评审作业，评审后撤销平台写权限也无法取得回执。
- 模拟取消已提交、租约尚未清理的中断点。整卡停止后 2 个真实临时 Git 工作树均移除，分支保留，租约 2 → 0，卡片 Blocked，工作流仍未就绪，无回执。

### 可复核命令与结果

在分支工作树根执行。产物位于忽略目录，运行日志分别为 `restore2.log`、`build.log`、`gate-regression.log`，结果在 `gate-regression-results/gate-regression.trx`。

```powershell
$d = ".work/gate-456/20261228-0830"
$proj = "Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj"
New-Item -ItemType Directory -Force $d | Out-Null
dotnet restore $proj --artifacts-path "$d/artifacts" -p:NuGetAudit=false > "$d/restore2.log" 2>&1
dotnet build $proj --artifacts-path "$d/artifacts" --no-restore --nologo > "$d/build.log" 2>&1
dotnet test $proj -p:CollectCoverage=false --artifacts-path "$d/artifacts" --no-build --no-restore --nologo --filter "FullyQualifiedName~TaskGateWorkerTests|FullyQualifiedName~AssignSkipDispatchTests|FullyQualifiedName~TaskCommandServiceTests" --results-directory "$d/gate-regression-results" --logger "trx;LogFileName=gate-regression.trx" > "$d/gate-regression.log" 2>&1
```

SDK 11.0.101，目标 net10.0。构建 0 错误、1,860 个警告，改动的 C# 文件无警告。TRX 共 164 项，全部通过，0 跳过。TaskGateWorkerTests 115 项（其中本次新增 17 项，含补收与过期接管），TaskCommandServiceTests 43 项，AssignSkipDispatchTests 6 项。
