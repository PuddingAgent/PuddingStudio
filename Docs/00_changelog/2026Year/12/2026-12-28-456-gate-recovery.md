---
title: "2026-12-28 #456 送验队列恢复与交付帖授权"
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "扫描到期的当前验收，按唯一宿主策略领取，允许逐卡授权的常驻 CLI 作者送验，并验证取消后的租约回收。"
categories: [docs, changelog]
tags: [tasks, gate, workflow]
related_docs: [Docs/14_reports/2026-12-28-456-gate-recovery.md, Docs/08_how_debuge/05-常见症状.md]
related_files: [Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs, Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateQueue.cs, Source/PuddingPlatform/Services/Tasks/TaskGateSchema.cs, Source/PuddingTaskPolicy/Tasks/TaskGatePolicy.cs, Source/PuddingPlatform/Services/Tasks/TaskGateSettlement.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskGateWorkerTests.Recovery.cs]
slug: changelog-2026-12-28-456-gate-recovery
draft: false
---

# 2026-12-28 #456 送验队列恢复与交付帖授权

任务 #456，分支 `fix/456-gate-recovery`，基线 `54f2716`。详见[核查与恢复步骤](../../../14_reports/2026-12-28-456-gate-recovery.md)。

- [队列](../../../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateQueue.cs)通过[未终结记录索引](../../../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskGateSchema.cs)发现到期记录。[消费者](../../../../Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs)只按唯一逐卡策略领取，缺失或重复时保留原单并告警，保留执行补收及合入清理入口。
- [策略](../../../../Source/PuddingTaskPolicy/Tasks/TaskGatePolicy.cs)增加可选 `PostAgentActorId`。[结算](../../../../Source/PuddingPlatform/Services/Tasks/TaskGateSettlement.cs)复核智能体本人的最新正式交付、当前 CLI 绑定、常驻资格和账号工作区写权限。更新[代码地图](../../../../Source/PuddingPlatform/Services/code_map.md)与[诊断手册](../../../08_how_debuge/05-常见症状.md)。
- [定向回归](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskGateWorkerTests.Recovery.cs)在修改前复现 `post_author_mismatch`。隔离构建 0 错误。回归 164/164 通过，0 跳过，其中新增 17 项。已验证同一验收从排队到结算、12 个越权反例被拒、权限撤销、换版去重与取消后两个租约释放。
- 文档校验覆盖 2,758 份 Markdown，元数据、目标、锚点均无错误。服务代码地图格式检查通过。
- 未合并、未部署。宿主仍需逐卡核准策略。本轮仅可操作 #456，未改线上四条验收及 #437_06 的两个租约。该卡须在独立授权下先保全文件、再停止并补齐当前版必需工作流。
