---
title: UX-A 审批前展示操作范围和回滚风险
author: hyfree
date: 2026-12-23
last_reviewed: 2026-12-23
status: archived
description: "审批卡首屏说明操作、文件或命令和撤销风险，原始请求合并为一个默认关闭的详情区。"
categories: [docs, changelog]
tags: [chat, ux, frontend]
related_docs: []
related_files: [Source/PuddingPlatformAdmin/src/taskPresentation/approval.ts, Source/PuddingPlatformAdmin/src/pages/chat/components/ApprovalCard.tsx, Source/PuddingPlatformAdmin/src/pages/chat/styles/approval.styles.ts]
slug: changelog-2026-12-23-uxa-approval
draft: false
---

# UX-A 审批前展示操作范围和回滚风险

审批卡首屏说明操作、文件或命令和撤销风险，原始请求合并为一个默认关闭的详情区。

- 独立规则处理命令、文件、补丁和缺少参数的请求。版本升至 6.82.0。保留过期、只读及仅批准一次的限制。
- `pnpm run test:task-rules` 9 项和 ApprovalCard Jest 8 项通过。文案扫描 672 个文件无命中。变异只读提示和默认展开状态均取红，复原后通过。
- 缺少路径、参数和备份凭据时不推断操作范围或承诺可回滚。

关联任务 `55cb260664ed4f5db89b756ee8338e88`。未部署，未重启 Core。
