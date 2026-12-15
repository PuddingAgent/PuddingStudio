---
title: PuddingStudio Linux x64 部署条件与首启验证
author: hyfree
date: 2026-12-15
last_reviewed: 2026-12-15
status: active
description: "Ubuntu 目标机具备 .NET 10 运行时。Core 两种发布方式在隔离 Linux 环境下均因启动凭据缓存依赖 Windows DPAPI 而退出。"
categories: [docs, reports]
tags: [puddingstudio, linux, deployment, bootstrap]
related_docs: [Docs/14_reports/PuddingStudio-Windows-x64-发布包首次启动验收-2026-12-12.md, Docs/00_changelog/2026Year/10/2026-10-02-移除废弃Docker部署链路.md, Docs/13_runbooks/KeyVault-配置凭据迁移.md]
related_files: [Source/PuddingDesktop/PuddingDesktop.csproj, Source/PuddingAgent/Program.cs, Source/PuddingHost/Hosting/PuddingDataRootBootstrapper.cs, Source/PuddingSecretReferences/BootstrapSecretFile.cs, Source/PuddingPlatform/Services/KeyVaultService.cs, Source/PuddingSecretReferences/SecretProtection.cs, Source/PuddingRuntime/Services/Plugins/HostToolContributions.cs, Source/Pudding.ToolPlugins.Windows/WindowsPluginWorkerFactory.cs]
slug: reports-puddingstudio-linux-x64-readiness-2026-12-15
draft: false
---

# PuddingStudio Linux x64 部署条件与首启验证

**本报告记录修复前的 `f821fc0` 基线。** 后续部署请参阅 [Linux Core 与 Web 运维手册](../13_runbooks/PuddingStudio-Linux-Core-Web.md)和[独立服务验收](../00_changelog/2026Year/12/2026-12-15-Linux独立服务与Web反代验收.md)。

该基线的[桌面项目](../../Source/PuddingDesktop/PuddingDesktop.csproj)使用 WinUI 3、WebView2 和 `win-x64`。单独发布 Core 和 Web 工作台可以成功生成 Linux 包，但六次启动均在监听 HTTP 之前退出。需要完整产品时，可沿用[已有首启验收的 Windows x64 路线](PuddingStudio-Windows-x64-发布包首次启动验收-2026-12-12.md)。该验收使用更早的提交。

## 检查范围

- 目标机只读核对，系统为 Ubuntu 24.04.4 LTS x86_64，已安装 .NET 和 ASP.NET Core 10.0.16、ICU 74。检查时默认 TCP 8080 无监听。未向目标机上传产物、运行应用或更改服务。
- 实际启动在本机 WSL 2 的 Ubuntu 26.04.1 x86_64 中进行。以非特权账号运行，单独的网络命名空间仅启用回环，每个用例使用独立临时数据目录。测试目录用完即清理。使用与目标机相同版本的 Ubuntu 24.04 ICU 和共享运行时安装包，按包索引校验 SHA-256。内核及系统基础库与目标机仍有差异。
- 代码基线为 `f821fc0`，GM 子模块为 `ae0ca442`。隔离导出已提交源码，排除主工作区未提交改动。Web 6.52.0 先从 `12fd695` 构建，两个提交间前端无变化。使用 pnpm 12.8.1 冻结依赖离线安装，生产构建及聊天包体积检查通过。
- Windows 上使用 .NET SDK 10.0.401 对 [Core 入口项目](../../Source/PuddingAgent/PuddingAgent.csproj)按 Release、`linux-x64` 分别还原和发布，均带 `wwwroot/admin/index.html`。框架依赖构建对凭据缓存的 `Protect` 和 `Unprotect` 报 CA1416。仓库已[移除旧 Docker 部署链路](../00_changelog/2026Year/10/2026-10-02-移除废弃Docker部署链路.md)。

## 启动复现

在 Linux 大小写敏感的临时目录解包，为应用入口设置执行权限。使用 Console 模式，传入独立的 `--data-root`，通过 `ASPNETCORE_URLS` 限定回环地址。自包含包启动 `./PuddingAgent`，框架依赖包启动 `dotnet PuddingAgent.dll`。测试密钥均随机生成，仅用于该次隔离测试。

| 初始配置 | 自包含 .NET 10.0.12 | 共享 .NET 10.0.16 |
|---|---|---|
| 空目录，无外部主密钥 | 启动异常 | 启动异常 |
| 空目录，提供 KeyVault 测试主密钥 | 启动异常 | 启动异常 |
| 同时预置有效的测试 JWT 签名密钥和 KeyVault 测试主密钥 | 启动异常 | 启动异常 |

六次均捕获到未处理的 `System.PlatformNotSupportedException`，子进程收到 SIGABRT，`/health/ready` 均未建立连接。首个失败点一致。

1. [Program.cs](../../Source/PuddingAgent/Program.cs) 第 66 行调用 [CreateBuilder](../../Source/PuddingHost/Hosting/PuddingApplicationHost.cs)，先准备数据目录。
2. [PuddingDataRootBootstrapper.cs](../../Source/PuddingHost/Hosting/PuddingDataRootBootstrapper.cs) 第 60、209、241 行依次进入登录签名密钥检查、缓存校验和缓存写入。预设普通签名密钥仍会尝试写缓存。
3. [BootstrapSecretFile.cs](../../Source/PuddingSecretReferences/BootstrapSecretFile.cs) 第 42 行使用 Windows DPAPI 的 `ProtectedData.Protect`。异常类型未被上层筛选器捕获。已有 Windows 缓存的读取同样依赖 `Unprotect`。启动缓存与 [KeyVault 主密钥](../../Source/PuddingPlatform/Services/KeyVaultService.cs)分开处理，详见[凭据迁移手册](../13_runbooks/KeyVault-配置凭据迁移.md)。

## Linux 适配和复测顺序

1. **先解决两处密钥持久化。** 启动凭据缓存和 [KeyVault 默认保护器](../../Source/PuddingSecretReferences/SecretProtection.cs)都需要适用 Linux 的安全存储。验证新建、重启解密以及存储不可用时的报错，避免静默写入明文或重置既有密钥。
2. **核对工具包路径和平台边界。** 两份 Windows 交叉发布包均在 `Tools/host-packages` 下包含 20 份声明，[加载器](../../Source/PuddingRuntime/Services/Plugins/HostToolContributions.cs)查找的 `tools/host-packages` 下为 0 份。另有[可执行插件主管](../../Source/Pudding.ToolPlugins.Windows/WindowsPluginWorkerFactory.cs)明确拒绝非 Windows 平台。这两项来自包检查与源码审阅，未执行到插件加载阶段。
3. **在目标系统重新验收。** 从空数据目录验证就绪接口、工作台资源、管理员初始化、登录、模拟模型首轮对话、重启后历史及凭据读取，再测试服务停止和数据目录租约释放。当前启动提前退出，这些项目均未通过端到端验证。
