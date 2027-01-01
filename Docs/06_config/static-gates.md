---
title: 工作区静态代码门禁
author: hyfree
date: 2027-01-01
last_reviewed: 2027-01-01
status: active
description: "配置工作区的静态检查、执行上限与自定义命令，并在阶段流转前核验提交存证。"
categories: [docs, config]
tags: [tasks, worktree, static-gates]
related_docs: [Docs/12_features/2027-01-01-调度策略模板全链路串联-静态代码门禁与生命周期多轮续航架构设计.md]
related_files: [Source/PuddingMechanicalGates/MechanicalStaticGateRunner.cs, Source/PuddingMechanicalGates/GateOptions.cs, Source/PuddingMechanicalGates/MechanicalGateReceipt.cs]
slug: config-static-gates
draft: false
---

# 工作区静态代码门禁

[机械检查组件](../../Source/PuddingMechanicalGates/code_map.md)读取 `<WorkspaceRoot>/config/static-gates.json`。文件可省略，默认启用全部内置检查。配置由工作区管理员维护，存放在被检查的工作树之外。

## 配置示例

```json
{
  "timeoutSeconds": 600,
  "maxOutputBytes": 262144,
  "maxFileBytes": 5242880,
  "disabledSuites": [],
  "extensions": [
    {
      "id": "list_projects",
      "fileName": "dotnet",
      "arguments": ["sln", "PuddingAgentNetwork.slnx", "list"],
      "prefixes": ["Source", "Tests"],
      "required": true,
      "enabled": true
    }
  ]
}
```

示例中的扩展列出主解中的项目。省略 `extensions` 时不执行额外命令。使用唯一的 `id`，`fileName` 可选 `dotnet`、`pnpm`、`node`、`python`。参数逐项填写，只用普通名称、选项与仓库内相对路径，禁止绝对路径、上级路径、命令拼接和敏感参数。扩展在工作树根执行。省略 `prefixes` 或填空数组时每次运行，否则按完整文件或目录前缀匹配。默认启用且必选，`required: false` 只记录失败。

- 单命令限时 1 至 3600 秒，超时终止进程树并记录退出码 124。
- 单命令标准输出和错误输出合计保留 256 至 16777216 字节，诊断最多 80 行。Git 路径列表裁剪后无法证明检查完整，会阻断交付。
- `maxFileBytes` 是单个提交文件的字节上限，默认 5 MiB。
- `disabledSuites` 可列出下表后三项。未知字段、非法限额和尝试禁用 Git 卫生检查都会阻断交付。

## 检查顺序

| 套件 | 触发条件与行为 |
|---|---|
| `git_hygiene_and_scope` | 每次执行。检查工作树归属、分支、提交、清洁状态、写入范围、锁文件、文件大小与凭据特征。改名按删除和新增两侧核对。 |
| `dotnet_build_arch_test` | C#、项目文件和 Directory.Build.* 变更。构建所属项目并经项目引用查找受影响测试，保留 PUDDING002/003。共享构建文件或无法定位归属时扩大到主解和全部测试项目。 |
| `frontend_static_budget` | 前端目录变更。在前端目录依次运行 check:layers、tsc、biome:lint、lint:ui-copy、build，最后一步含 Chat 包体预算。 |
| `docs_frontmatter_links` | Docs 下的 Markdown 变更。对仍存在的文档检查 Front Matter 和链接，删除文档时加跑全量链接校验，查找指向旧地址的引用。 |

## 调用和核验

1. 调用方持有独占的链接工作树租约，预先完成依赖还原和前端安装。命令依赖宿主 PATH，构建与测试均使用 `--no-restore`。工作目录校验和超时保护无法替代系统级沙箱，运行不受信任的构建脚本时需使用隔离执行环境。
2. 用主仓库根、工作区根和工作区签名密钥创建 `MechanicalStaticGateRunner`。HMAC-SHA256 使用至少 32 字节的随机密钥，由宿主安全保管，禁止放入配置、命令或子进程环境。
3. 从分派记录构造 `MechanicalGateRequest`，包含工作树绝对路径、分支、完整基线和交付提交号、规范化的仓库相对写入范围。仅在任务明确允许全仓写入时传 `.`。调用 `RunAsync`。
4. 必选失败时读取 `Failure`，返回实施方修复。全部通过后再次核对提交和工作树，签发 `MechanicalGateReceipt`。使用同一密钥及原请求调用 `VerifyReceipt` 核验。检查明细、提交、写入范围或有效配置变化会使核验失败。消费方还应确认当前交付仍指向原提交。

[阶段调度设计](../../Docs/12_features/2027-01-01-调度策略模板全链路串联-静态代码门禁与生命周期多轮续航架构设计.md)规定由调用方管理重试、会话和验收流转。
