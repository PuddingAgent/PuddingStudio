---
title: 工作区 GitHub 与提交搜索
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-30
status: active
description: "工作区按项目读取 Issue、PR 和检查，记录任务目标来源并按交付提交对照 CI。"
categories: [docs, architecture]
tags: [github, git, workspace, search]
related_docs: [Docs/07_architecture/工作区Git只读接口.md, Docs/12_features/2026-12-27-PuddingStudio工作空间开发协作方案.md]
related_files: [Source/PuddingPlatform.Api/Controllers/Api/WorkspaceGitHubApiController.cs, Source/PuddingGit/GitHubCommand.cs, Source/PuddingGit/GitHubReader.cs, Source/PuddingPlatform/Services/Tasks/TaskGitHubIssues.cs, Source/PuddingPlatform/Services/WorkspaceRepositorySearch.cs]
slug: architecture-workspace-github-and-search
draft: false
---

# 工作区 GitHub 与提交搜索

[控制器](../../Source/PuddingPlatform.Api/Controllers/Api/WorkspaceGitHubApiController.cs) 使用 `/api/workspaces/{workspaceId}/` 前缀，沿用[只读 Git 接口](工作区Git只读接口.md)的身份、工作区和 `ws:git.read` 检查。所有请求可带当前项目的 `rootId`，失效时返回 404。返回内容禁止缓存。无登录返回 401，无权返回 403。普通用户看不到标题、提交说明和检查名称中的本机绝对路径，具备 `ws:files.physical_path.view` 的用户和管理员可查看。

## 接口

| 方法与后缀 | 结果 |
|---|---|
| `GET github/issues`、`GET github/pulls` | `available, rootId, repository, items`，各最多 100 条，含已关闭条目。每项含 `number, title, state, url`，PR 另含 `headCommit`。 |
| `GET github/issues/{number}` | 指定 `issue` 与本工作区关联的 `taskIds`。 |
| `GET github/pulls/{number}/checks` | `items` 中一条 PR，含同次读取的 `headCommit` 与 `checks`。检查含名称、状态和可空结论。 |
| `PUT github/tasks/{taskId}/issues/{number}` | 另需工作区 Write。无请求体。确认任务归属和远端 Issue 后，仅在本地保存关联。重复调用返回同一 `source`，不会重复建行、改写任务或通知 GitHub。 |
| `GET github/tasks/{taskId}/issues` | 本地目标来源列表 `items`，每项含 `kind=github-issue, taskId, number, url`。不调用 gh。 |
| `GET github/tasks/{taskId}/deliveries/{deliveryId}/checks` | 按冻结交付的 `headCommit` 查询工作流 `items`，`runsAvailable` 表示读取是否成功。可传 `pr` 编号取得 `pull` 及其检查。仅 `matchesDelivery=true` 表示 PR 头提交与交付一致。无法对照时为 null。 |
| `GET git/search?q=关键词` | 全局搜索的仓库来源。返回 `items`，每项含 `kind`（commit、issue、pr）、`id, title, url, commit`。按 `kind` 和 `id` 区分条目，可用完整提交 ID 打开 Git 差异。 |

## 范围与降级

- [命令工厂](../../Source/PuddingGit/GitHubCommand.cs) 只允许 `issue list/view`、`pr list/view` 和 `run list`。以本地配置中的单一 github.com origin 绑定仓库，支持 HTTPS、SSH 和 git@ 形式。拒绝带凭据的 URL、替换仓库参数与自定义选项。gh 自行使用本机登录，无需向平台提供令牌。进程默认限时 10 秒，标准输出上限 2 MiB，标准错误最多读取 64 KiB，均不记录原文。
- 缺少项目、Git 或仓库时返回 200、`available=false` 和空数组。未配置 GitHub、缺 gh、未登录、离线、数据超限或响应无效时，受影响的远端查询不可用。客户端应区分不可用与查询成功但列表为空。CI 失败仍是有效的检查结果。
- [任务来源](../../Source/PuddingPlatform/Services/Tasks/TaskGitHubIssues.cs) 以工作区、项目根、规范化仓库、Issue 编号和任务 ID 联合去重。切换项目或仓库后旧关联不可见。没有远端正文或检查缓存。对照结果不改变验收状态。
- [搜索](../../Source/PuddingPlatform/Services/WorkspaceRepositorySearch.cs) 接受 1 到 128 个字符。本地 Git 按提交说明字面查找，支持至少 7 位的唯一提交哈希前缀，最多 50 项。Issue 和 PR 分别在列表中按标题或编号匹配，输入 `#123` 可直接查列表外的编号。普通查询文本不会发给 GitHub。结果达到读取上限可能返回 `truncated=true`。两个远端来源分别报告 `issuesAvailable` 与 `pullsAvailable`，不影响本地提交命中。

相关设计见[工作空间开发协作方案](../12_features/2026-12-27-PuddingStudio工作空间开发协作方案.md)。
