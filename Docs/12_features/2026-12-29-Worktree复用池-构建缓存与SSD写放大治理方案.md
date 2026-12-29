---
title: PuddingAgent Git Worktree 复用池、构建缓存与 SSD 写放大治理方案
author: hyfree
date: 2026-12-29
last_reviewed: 2026-12-29
status: proposed
description: "针对多智能体并发开发下 Git Worktree 与构建产物导致的硬盘空间爆炸（实测 101 GB）与 SSD 持续写入损耗（写放大）双痛点，提出热工作树槽位复用池、pnpm 同盘硬链接与免重装护栏、.NET 构建产物配额淘汰及平台全生命周期自动 GC 架构方案。"
categories: [docs, features]
tags: [git, worktree, pnpm, dotnet, ssd, storage, gc, architecture]
related_docs: [Docs/13_runbooks/Git-worktree.md, Docs/12_features/2026-12-29-Git控制台增强方案.md, Docs/10_conventions/组件化交付规程.md]
related_files: [Source/PuddingWorkspaceIsolation/WorkspaceIsolationManager.cs, Source/PuddingPlatform/Services/Agents/TaskCrewWorktrees.cs, Tools/Dev/worktree.py, Source/PuddingPlatformAdmin/pnpm-workspace.yaml, Source/PuddingPlatformAdmin/.npmrc, Directory.Build.props]
slug: features-worktree-pool-cache-ssd-wear-governance-2026-12-29
draft: false
---

# PuddingAgent Git Worktree 复用池、构建缓存与 SSD 写放大治理方案

> **问题背景（2026-12-29 本机实测）**：本仓库 `.git` 本体仅 **723 MB**、纯源码约数十 MB，但当前仅可盘点到的 25 棵滞留 worktree 与构建产物已占用 **~101 GB** 硬盘空间，且每次新开智能体任务都会引发数 GB 级别的冷检出与冷编译写入，持续加剧物理 SSD 的写放大（TBW 损耗）。

---

## 一、现状量化诊断：空间爆炸与 SSD 损耗的双重根因

### 1.1 本机实测磁盘账单

| 路径 | 实测占用 | 数量 / 构成 | 根本成因 |
|---|---:|---|---|
| `C:\Users\hyfree\.codex\worktrees` | **48.1 GB** | 外部 CLI 历史树（占 C 盘） | 跨盘符建树导致 `pnpm` 无法与 `D:/pnpm-store` 硬链接，退化为物理全量拷贝 + 无自动回收 |
| 主仓 `temp\build\*` | **16.9 GB** | 8 个历史验证/Guardian 目录 | `guardian`（4.4 GB）、`verify-444`（3.0 GB）等构建目录缺少滚动保留上限 |
| 单个开发树 `D:\CodeProject\PuddingAgent\wt495` | **16.0 GB** | `.work` 9.8 GB + `Tests` 3.7 GB + `Source` 2.0 GB | 单树内重复生成临时工作目录与全量 `.NET` 测试产物 |
| `D:\Data\runtime\crew-work` | **9.0 GB** | **15 棵** 托管任务工作树 | [TaskCrewWorktrees.cs](../../Source/PuddingPlatform/Services/Agents/TaskCrewWorktrees.cs#L103) 仅在「无改动且 HEAD 未变」时回收，任务有提交或留产物即永久滞留 |
| 主仓 `Source+Tests` 产物与依赖 | **8.2 GB** | `bin/obj` 6.9 GB + `node_modules` 1.24 GB | 全方案编译产物与前端依赖常驻 |
| `D:\Data\workspaces\default\.pudding-pipelines\worktrees` | **2.95 GB** | **7 棵** 流水线工作树 | 其中 **5 棵** 卡在 `locked initializing`，[WorkspaceIsolationManager.cs](../../Source/PuddingWorkspaceIsolation/WorkspaceIsolationManager.cs#L100) 超时杀进程后未解锁清理 |

### 1.2 为什么 SSD 损耗（写放大）比空间占用更隐蔽、更致命？

每次「新建冷 Worktree → 跑测试/前端 → 丢弃再建」都会触发 **三波无效物理写入**：

1. **Git 冷检出写入**：每次新建目录将全仓数千文件重新落盘；若触发 30 秒超时强杀，白写半成品还留下永久 `locked initializing` 残骸。
2. **.NET 冷编译写入（最大 TBW 杀手）**：新目录没有任何 `obj/` 增量缓存，跑一次全量构建/测试就向 SSD 写入 **4–10 GB** 的中间编译文件、NuGet DLL 副本与 PDB。若多智能体日均执行 15–20 次任务，**日均无效写入达 80–150 GB（月均 2.5–4.5 TBW）**。
3. **前端 `pnpm` 跨盘拷贝与 NTFS 元数据风暴**：
   - 本机 `pnpm store` 位于 `D:/pnpm-store\v11`。一旦 worktree 落在 `C:` 盘（如 `.codex\worktrees`），NTFS 无法跨盘硬链接，每次安装直接物理写入 **1.24 GB**；
   - 即使同在 `D:` 盘，每次新建冷目录执行 `pnpm install` 仍要在 NTFS MFT 中创建数万个目录项、硬链接与符号链接，并重跑 [pnpm-workspace.yaml](../../Source/PuddingPlatformAdmin/pnpm-workspace.yaml) 中配置的 `allowBuilds` 原生构建脚本（`esbuild` / `puppeteer-core` / `core-js`）及 `.umi` 生成，造成严重的 **随机小块写与 SSD GC 写放大（WAF）**。

---

## 二、总体治理目标（空间与写损耗双收敛）

| 核心指标 | 现状基线 | 治理目标 | 核心手段 |
|---|---:|---:|---|
| 平台托管 Worktree + 临时构建总占用 | **~53 GB**（含外部 C 盘达 101 GB） | **≤ 12 GB**（常数上限，不随任务数增长） | 固定热槽位池（3–5 槽）+ 滚动配额淘汰 |
| 单次智能体任务平均物理 SSD 写入量 | **~4–10 GB / 任务** | **≤ 0.2–0.5 GB / 任务（↓ 90%+）** | 热槽位复用（.NET 增量编译 + pnpm 指纹免重装） |
| 历史僵尸树 / `locked initializing` 残留 | 25 棵滞留（5 棵卡死） | **0 长期僵尸树** | 超时自愈回滚 + 后台 GC Worker 自动回收 |
| 前端 `node_modules` 跨盘物理副本 | 跨盘每树 1.24 GB | **全同盘硬链接（物理增量 ≈ 0）** | 强制同盘校验 + 禁止托管树落 C 盘 |

---

## 三、四大核心架构设计

### 支柱一：热工作树槽位池（Warm Worktree Pool）—— 同时治空间与治写放大的核心

**核心思想**：从「每个任务/节点冷建一棵新树」彻底改为「**每个 Git 仓库维护固定数量的常驻热槽位（Warm Slot），任务按租约借用、结案后热复位归还**」。

#### 1. 目录规划与槽位配额
- 统一落盘在 **`pnpm store` 所在同盘** 的受控根目录（例如 `D:\Data\worktree-pool\<repoHash>\slot-01` ~ `slot-04`，替代分散在 `crew-work` 和 `.pudding-pipelines` 的无限散落目录）；
- 默认池上限 `MaxSlots = 4`（可按并发智能体数量在 `system.json` 配置 `2–6`）；**严禁任何托管工作树落到 `C:` 盘**。

#### 2. 槽位状态机

```mermaid
stateDiagram-v2
    [*] --> IdleWarm: 首次初始化(含一次基线编译与依赖)
    IdleWarm --> Leased: 任务/节点租借(切新分支, 零冷拷贝)
    Leased --> PendingReview: 任务提交完成, 等待验收/合入
    PendingReview --> Resetting: 已合入 master 或已取消/废弃
    Leased --> Resetting: 失败/中止且无未提交成果
    PendingReview --> Retained: 含未合入关键改动且需长期保留
    Retained --> Resetting: 人工确认释放或合入后
    Resetting --> IdleWarm: 热复位(保留增量缓存, 清理业务脏文件)
```

#### 3. 「热复位（Hot Reset）」协议 —— 把 6 GB 冷写压到 < 50 MB
槽位归还到 `IdleWarm` 时，**绝不删除目录重来**，而是执行受控热复位：
1. 校验无活跃进程句柄、无 Git 锁、无未提交/未合入保护状态（保护红线完全沿用 `#449` [Git-worktree.md](../13_runbooks/Git-worktree.md)）；
2. `git checkout --detach <latestDefaultBranch>` + `git reset --hard`；
3. **选择性清理业务脏文件，显式保留增量缓存**：
   - 执行 `git clean -fd -e Source/PuddingPlatformAdmin/node_modules -e "**/obj/**" -e "**/bin/**"`；
   - **彻底清空**短命非复用大目录：`temp/`、`.work/`、`Source/PuddingPlatformAdmin/dist/`；
4. 删除已合入的临时任务分支引用，将槽位标记为 `IdleWarm` 等待下一次租借；
5. 下一个任务租借该槽位时，仅需 `git checkout -B <newTaskBranch> <baseRef>`——**Git 只重写两分支差异文件（几十 KB），.NET 只增量重编改动程序集，`pnpm` 命中指纹直接跳过安装！**

> **保留现场兜底**：若某任务完成后尚未合入（例如等待人工评审 2 天），其提交已安全保存在 Git 分支对象库中（`.git` 共享），**不需要长期霸占一整棵 4 GB 的槽位目录**！只需确保工作区干净、改动已 `commit` 到任务分支，槽位即可立刻安全复位归还池中；后续若需返工，任意空闲槽位 `git checkout <existingTaskBranch>` 即可秒级恢复现场！

---

### 支柱二：`pnpm` 同盘硬链接与 Lockfile 指纹免重装护栏

严格遵守 `AGENTS.md`「前端统一使用 pnpm」约束，进一步消除前端依赖的物理拷贝与 NTFS 元数据写放大：

1. **同盘硬门禁（启动与建槽前强制校验）**：
   - 平台启动或初始化槽位池时，调用 `pnpm store path` 校验 `StoreDir` 与 `WorktreePoolRoot` 的盘符一致（如均为 `D:`）；
   - 若检测到跨盘（例如外部工具把 worktree 建在 `C:` 而 store 在 `D:`），立即记录告警并阻断托管池跨盘创建，强制引导至同盘目录。
2. **`.npmrc` 显式硬化**：
   - 在 [Source/PuddingPlatformAdmin/.npmrc](../../Source/PuddingPlatformAdmin/.npmrc) 显式声明：
     ```ini
     legacy-peer-deps=true
     package-import-method=hardlink
     prefer-offline=true
     ```
   - 确保同盘下 100% 走 NTFS 硬链接，**多棵槽位的 `node_modules` 物理磁盘增量趋近于 0**。
3. **Lockfile 指纹免重装护栏（零 MFT 写入）**：
   - 在槽位根目录维护指纹文件 `.pudding-cache/pnpm-lock.sha256`；
   - 智能体/流水线准备前端环境前，先计算当前分支 `Source/PuddingPlatformAdmin/pnpm-lock.yaml` 的 SHA-256：
     - **哈希一致且 `node_modules/.modules.yaml` 存在** → **直接跳过 `pnpm install`（0 磁盘写入、0 postinstall 重跑、耗时 0 秒）**；
     - **哈希变化** → 仅增量执行 `pnpm install --frozen-lockfile --prefer-offline` 并刷新指纹。
4. **按任务类型跳过前端安装**：
   - 后端 C#、纯文档、纯调研任务禁止触碰 `Source/PuddingPlatformAdmin` 安装与构建；对纯文档/纯前端只读或轻量任务，可按需启用 `git sparse-checkout` 进一步削减无关文件检出。
5. **外部 CLI 工具（如 Codex）工作树目录统一重定向**：
   - 针对本机 `C:\Users\hyfree\.codex\worktrees` 暴涨至 **48.1 GB** 的问题，在开发运行手册与环境检查中增加指引：避免让外部 CLI 在 `C:` 盘无限沉淀历史 worktree，统一纳入盘点与定期清理，或在 `D:` 同盘挂载执行。

---

### 支柱三：.NET 构建产物外置、配额淘汰与低写放大规范

1. **按需增量编译，禁止滥用全仓构建**：
   - 复用池内的 `.NET` 增量编译依赖各槽位保留的 `obj/` / `bin/`（结合 [组件化交付规程](../10_conventions/组件化交付规程.md)，改动单个组件如 `PuddingGit` 时仅编译该 `.csproj` 与对应测试项目，单次写入从数 GB 降至几十 MB）；
   - 仅当跨 TFM 或构建异常时才显式清理单槽位 `obj/bin`，禁止在常态脚本中习惯性执行 `dotnet clean`。
2. **`temp/build/*` 与 `.work/*` 硬性配额与滚动淘汰**：
   - **Guardian 构建目录（`temp/build/guardian/`，当前 4.4 GB）**：引入滚动保留策略，**最多保留最近 2 次构建目录**（当前运行版 + 上一健康回滚快照来源），新版本进入 `healthy` 后自动删除更早的 `<id>` 目录；
   - **验证/临时构建目录（`temp/build/*`，当前 16.9 GB）**：规定统一命名与生命周期，平台或清理任务按 **TTL = 48 小时 + 总容量上限 = 6 GB（LRU 淘汰）** 自动清理非活跃目录；
   - **严禁在 worktree 内创建不受控的 `.work/` 副构建树**（如 `wt495\.work` 单目录即占 9.8 GB），所有定向发布/验证输出统一走外置可回收构建根。
3. **Windows 宿主级零写入加速建议（可选基础设施，强烈推荐）**：
   - **Windows 11 Dev Drive（ReFS）**：划出一块 60–100 GB 的 Dev Drive（ReFS 文件系统）专门承载 `worktree-pool`、`pnpm-store` 与 NuGet 缓存；ReFS 原生支持 **Block Cloning（写时复制 CoW）**，.NET 构建复制大量 DLL 到 `bin/` 时几乎不产生真实物理写入，直接大幅延长 SSD 寿命并提速 20–30%；
   - **可选 RAMDisk（内存充裕 ≥ 64 GB 机器）**：可将短命高频的 `temp/test-out`（SQLite 临时测试库、覆盖率临时报告）指向 4–8 GB RAMDisk，实现零 SSD 写入损耗。

---

### 支柱四：全生命周期自动 GC 与僵尸锁自愈

1. **修复 `WorkspaceIsolationManager` 超时遗留 `locked initializing` 缺陷**：
   - 改造 [WorkspaceIsolationManager.cs](../../Source/PuddingWorkspaceIsolation/WorkspaceIsolationManager.cs#L100)：
     - `git worktree add` 执行超时或非零退出时，在 `catch` 分支内自动执行清理：`git worktree unlock <dir>`（忽略未锁错）→ 删除空/半成品目录 → `git worktree prune`，彻底消灭卡死在 `locked initializing` 的孤儿树；
     - 为大仓首次检出适当放宽冷建超时至 90 秒（启用槽位池后冷建只发生 4 次，后续复用耗时 < 1 秒）。
2. **后台 `WorktreeGarbageCollectorWorker`（定时安全 GC 服务）**：
   - 串行获取 `.git/pudding-lifecycle.lock`（与 `#449` [worktree.py](../../Tools/Dev/worktree.py) 共享同一互斥锁，防并发冲突），每 30 分钟扫描一次：
     1. **孤儿初始化锁自愈**：`locked initializing` 持续超过 30 分钟且无对应活跃 Run/Process → 自动解锁并清理；
     2. **已结案任务树回收**：关联任务处于 `Completed / Closed / Cancelled / Archived`，且通过全部安全红线（干净工作树 + 分支已合入 `master` 或已标 `accepted` + 过冷却期 12h + 非主树/非宿主树/无嵌套 `.git`）→ 属槽位池则**热复位回池**，属历史旧目录（`crew-work` / `.pudding-pipelines`）则带 `includeBuildOutputs=true` 安全移除并清理 `iso_*.json` 回执；
     3. **构建缓存滚动淘汰**：清理超期/超配额的 `temp/build/*` 与旧 `guardian/<id>`；
     4. **容量水位可观测与手动入口**：在 Studio Git 控制台「工作树」面板（衔接 [Git 控制台增强方案](2026-12-29-Git控制台增强方案.md) §6）直接展示「当前槽位池状态（4 槽占用/空闲）、总磁盘占用估算、可安全回收空间、一键预演与回收」，超过阈值（如 > 20 GB）在系统运行中心发出温和提醒。

---

## 四、分阶段实施路线与验证门禁

遵循「先立见成效清理 + 护栏止血 → 再建复用池与自动 GC → 最后接入控制台可观测」的 4 阶段演进：

| 阶段 | 任务内容 | 主要改动范围 | 预期收益 |
|---|---|---|---|
| **Phase 1（立即可做 · 止血）** | 1. 盘点并人工确认清理现有滞留：`C:\Users\hyfree\.codex\worktrees`（48.1 GB）、过期 `temp\build\*`（~12+ GB）、5 棵 `locked initializing` 流水线树与已合入的 `crew-work` 历史树；<br>2. 落地 `.npmrc` 硬链接显式配置与 `pnpm-lock.sha256` 跳过重装脚本 | 运维清理 + `Source/PuddingPlatformAdmin/.npmrc` + `Tools/Dev/` | **当场释放 50–70 GB 磁盘**，杜绝跨盘/重复安装 |
| **Phase 2（核心治本 · 复用池）** | 在独立组件 `PuddingWorkspaceIsolation` 实现 `WarmWorktreePool`（租借、热复位保留 `node_modules`/`obj`/`bin`、同盘校验、超时自愈解锁），单测过门禁后接入 `TaskCrewWorktrees` 与流水线 | `Source/PuddingWorkspaceIsolation/**`<br>`Source/PuddingPlatform/Services/Agents/TaskCrewWorktrees.cs` | 磁盘占用封顶为固定槽位常数，**单任务 SSD 写入下降 85–90%** |
| **Phase 3（自动 GC · 零僵尸）** | 落地后台 `WorktreeGarbageCollectorWorker`（共用 `pudding-lifecycle.lock`，自动回收已结案树、自愈超 30m 僵尸锁）+ Guardian/临时构建目录滚动保留策略（最多留 2 版 / 配额 6 GB） | `Source/PuddingPlatform/Services/Tasks/`<br>`Source/PuddingDesktop.Guardian/` | 彻底告别人工清盘与僵尸树堆积 |
| **Phase 4（可观测 · UI 闭环）** | 结合 `#485/#486` Git 控制台「工作树」分区展示热槽位池状态、磁盘估算与一键预演清理；文档补充 Dev Drive（ReFS）开启指南 | `Source/PuddingPlatformAdmin/src/components/git/WorktreesPanel.tsx`<br>`Docs/13_runbooks/Git-worktree.md` | 空间与写健康度全程可视、可控 |

### 核心验收标准
1. **空间上限验证**：连续串行/并发执行 10 个模拟智能体任务（含前后端修改与测试），工作树池总目录数始终 `≤ MaxSlots`（如 4），总物理磁盘占用不再随任务数线性增长。
2. **SSD 写放大验证**：同一热槽位连续切换 2 个 `pnpm-lock.yaml` 未变的任务分支，命中指纹跳过 `pnpm install`（耗时 `< 1s`、0 依赖文件重写）；改动单个 C# 文件编译耗时与写入字节数比冷目录下降 `≥ 80%`。
3. **安全防误删验证**：含未提交改动、未合入分支、嵌套 `.git`、活跃进程占用或主工作树的目录 **100% 受保护不被热复位或回收**；模拟 `git worktree add` 超时中断后，0 残留 `locked initializing` 僵尸项。
