---
title: "C# 索引 MSBuild 注册回退修复（2026-12-20）"
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "记录 C# 索引注册回退问题和修复验证。"
categories: [docs, changelog]
tags: [索引, 注册回退修复]
related_docs: []
related_files: [Source/PuddingCodeIntelligence/CSharp/RoslynWorkspaceBootstrapper.cs]
slug: changelog-2026-12-20-csharp索引msbuild注册回退修复
draft: false
---

# C# 索引 MSBuild 注册回退修复（2026-12-20）

## 现象

宿主日志 `D:\Data\logs\system\pudding-*.log` 自 **2026-12-18 14:11** 起每 ~30 分钟报：

```
[ERR] [tag:RoslynCSharpIndexer] Opening the C# workspace for a batch failed
System.InvalidOperationException: No instances of MSBuild could be detected.
   at Microsoft.Build.Locator.MSBuildLocator.RegisterDefaults()
   at PuddingCodeIntelligence.CSharp.RoslynWorkspaceBootstrapper.EnsureMsBuildRegistered() ... line 59
```

`CodeSourceMaintenance` 随之 `extract-failed`（C# 文件走 Roslyn 的批量抽取全部失败）。

## 根因（已实证）

- 12-18 **14:10** 装了 .NET SDK **11.0.101**（`C:\Program Files\dotnet\sdk\11.0.101`，MSBuild 11 的 runtimeconfig 为 `tfM net11.0`），旧的 10.0.401 目录已被清空；
- 宿主跑在 **.NET 10 运行时**（10.0.16）；`MSBuildLocator.RegisterDefaults()` 只接受「major/minor ≤ 当前运行时」的 SDK（MSBuildLocator 源码 `DotNetSdkLocationHelper.GetInstance`）⇒ 11.0.101 被过滤、10.0.x 不存在 ⇒ 0 个实例；
- 实测小探针（`temp\mbtest`，net10.0 + Microsoft.Build.Locator 1.11.2）复现：`QueryVisualStudioInstances()` → 0；`RegisterDefaults()` → 上述异常；而 `AllowAllRuntimeVersions = true` → 取到 SDK 11.0.101，注册后 `MSBuildWorkspace.OpenProjectAsync` 能正常打开工程（docs=4, refs=167）。

## 修复

`Source/PuddingCodeIntelligence/CSharp/RoslynWorkspaceBootstrapper.cs`：

- `EnsureMsBuildRegistered` 改为实例方法，新增 `RegisterMsBuild()`：先调 `MSBuildLocator.RegisterDefaults()`；
  若抛 `InvalidOperationException`，则 `QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions { DiscoveryTypes = DiscoveryType.DotNetSdk, AllowAllRuntimeVersions = true })` 取版本最高者 `RegisterInstance`，并写一条 `LogInformation`（记录运行时与 SDK 版本/路径）；仍为空则原样抛出；`MSBuildLocator.IsRegistered` 已注册时不重复。
- 新增 `internal static SelectHighestVersion` / `MaxByVersion`（后者可注入版本选择器，便于单测构造假实例）。

## 测试（`Source/PuddingCodeIntelligenceTests/CSharp/RoslynWorkspaceBootstrapperRegistrationTests.cs`）

- `MaxByVersion_ReturnsHighestVersion`、`MaxByVersion_Empty_ReturnsNull`
- `OpenWorkspaceAsync_RegistersMsBuild_WhenRegisterDefaultsFindsNothing`（回归：空目录 descriptor 走 `OpenWorkspaceAsync`，断言不抛且 `MSBuildLocator.IsRegistered`）
- 全量 `PuddingCodeIntelligenceTests` **154/154** 通过。
- 变异取红：把 `catch (InvalidOperationException)` 加 `when (false)`（等价于不回退）→ 该回归用例失败（`No instances of MSBuild could be detected`）；复原并 `dotnet build -t:Rebuild` 后 38/38（CSharp）与 154/154 全绿。

## 部署

代码改动待在下次 `bootstrap_reboot` 后生效（本次未重启宿主）。
