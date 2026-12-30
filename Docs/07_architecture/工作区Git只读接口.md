---
title: 工作区 Git 只读接口
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-30
status: active
description: "按工作区与角色读取智能体工作树、实时改动、提交和冻结交付。"
categories: [docs, architecture]
tags: [git, workspace, api]
related_docs: [Docs/12_features/2026-12-27-PuddingStudio工作空间开发协作方案.md, Docs/12_features/2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md]
related_files: [Source/PuddingPlatform.Api/Controllers/Api/WorkspaceGitApiController.cs, Source/PuddingPlatform/Services/WorkspaceGitReader.cs, Source/PuddingGit/GitRepository.cs]
slug: architecture-workspace-git-read-api
draft: false
---

# 工作区 Git 只读接口

[控制器](../../Source/PuddingPlatform.Api/Controllers/Api/WorkspaceGitApiController.cs)统一使用 `GET /api/workspaces/{workspaceId}/git/` 前缀，支持从工作空间查看当前改动，也可从任务进入指定轮次的交付。设计依据见[工作空间开发协作方案](../12_features/2026-12-27-PuddingStudio工作空间开发协作方案.md)与[权限治理方案](../12_features/2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md)。

## 授权与定位

- 每次请求校验登录、启用状态和工作区读取权限。Admin 以外的账号还须从账号角色的 `PermissionsJson` 获得 `ws:git.read`。已有工作区管理权限本身不授予 Git 访问权。
- Admin 或另有 `ws:files.physical_path.view` 的读取者可见 `projectPath`、选中工作树的 `worktreePath`、状态项的 `physicalPath` 和比较结果的 `physicalPaths`。普通读取者没有这些字段，标题、提交说明和补丁中识别出的绝对路径也会遮盖。遮盖可能影响补丁行的显示，内容仅供审阅。
- 返回体含 `isRepository`、`rootId`、`worktreeId` 和 `data`。根目录沿用文件浏览的项目路径或托管工作区。普通目录返回 200、`isRepository=false` 和 `data=null`，不向父目录查找仓库。
- 各路由均可带 `rootId` 锁定当前根。仅状态、分支、历史与实时比较可带 `worktreeId`。两个标识均来自服务端，路径只接受项目内以斜杠分隔的相对路径。版本使用分支列表或历史给出的完整提交 ID。

## 路由和 data

| 后缀 | 参数与结果 |
|---|---|
| `worktrees` | `items` 按平台分配记录或任务阶段匹配 [TaskCrewWorktrees](../../Source/PuddingPlatform/Services/Agents/TaskCrewWorktrees.cs) 租约和 Git 登记。每项含工作树、任务、轮次、执行者、分支、基线与当前提交。分别用 `occupied` 和 `locked` 表示任务占用及 Git 锁。未受管的同仓工作树不展示。 |
| `status` | `branch`、`head`、`changes`、`truncated`。每项的 `index` 与 `workingTree` 分别表示暂存和未暂存状态，点号表示无变化，问号表示未跟踪。重命名附 `originalPath`。 |
| `branches` | `items` 返回本地分支的 `name`、`commit` 和 `current`。 |
| `history` | `offset` 默认 0，最大 100000。每页 `limit` 默认 30，范围 1 到 100。可用 `from` 固定起点。返回 `items`、`hasMore`、`truncated`。 |
| `diff` | `kind` 默认 `working-tree`，比较 HEAD 与当前已跟踪内容。可选 `staged`、`unstaged`、`untracked`、`commit`、`range`。单次提交传 `to`，范围传 `from` 和 `to`。可用 `path` 指定文件，未跟踪文件必须逐个指定。 |
| `tasks/{taskId}/deliveries` | 按新到旧列出最近 100 个已冻结的交付，含 `deliveryId`、`revision`、`baseCommit`、`headCommit` 和 `frozenAt`。清单只表示已有冻结记录，不表示已通过验收。 |
| `tasks/{taskId}/deliveries/{deliveryId}/diff` | 直接返回该次冻结的基线与交付补丁。可传同任务更早的 `previousDeliveryId` 比较两次交付的提交。该路由拒绝自选工作树和提交。 |

比较结果含 `kind`、`baseCommit`、`headCommit`、`files`、`patch`、`truncated`。冻结补丁和两版对比分别标记为 `delivery`、`delivery-comparison`。缺少快照时应提示用户查看工作中的改动，不能自动把当前内容当成交付。

## 限制与失败

[Git 读取组件](../../Source/PuddingGit/code_map.md)默认单进程限时 10 秒，标准输出上限 2 MiB。结果截断时可缩小分页或文件范围。未跟踪文件按已验证句柄读取，超过 1,000,000 字节只标记截断，二进制只返回摘要。受限路径不参与文件展示，包含受限文件的整份补丁拒绝返回。配置了本地可执行 clean 或 process 过滤器的仓库不开放读取。

未登录返回 401，无权限返回 403，参数错误返回 400，失效的引用或不可见的资源返回 404，读取失败返回 503，超时返回 504。客户端可刷新列表重新定位。
