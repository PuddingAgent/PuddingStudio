---
title: 2026-12-25 Webhook、WebSocket 与管理接口权限修复
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "限制外部消息接入、密钥库与全局管理写入，核对工具审批规则归属。"
categories: [docs, changelog]
tags: [security, webhook, websocket, authorization]
related_docs: []
related_files: [Source/Pudding.Connectors/WebhookConnector.cs, Source/Pudding.Connectors/WebSocketConnector.cs, Source/PuddingStudio.Api/Controllers/WebhookController.cs, Source/PuddingStudio.Api/Controllers/WebSocketController.cs, Source/PuddingPlatform.Api/Controllers/Api/KeyVaultController.cs, Source/PuddingPlatform.Api/Controllers/Api/AppRoleApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/ChannelProviderApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/SkillPackageApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/SkillHubController.cs, Source/PuddingPlatform.Api/Controllers/Api/ToolApprovalAdminApiController.cs, Source/PuddingPlatform/Services/ApiSurfacePolicy.cs, Tests/PuddingHost.Tests/Hosting/ApiBoundaryTests.cs, Tests/PuddingHost.Tests/Hosting/ConnectorSecurityTests.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Controllers/Api/ToolApprovalAdminApiControllerTests.cs]
slug: changelog-2026-12-25-p0-ingress-api-authorization
draft: false
---

# 2026-12-25 Webhook、WebSocket 与管理接口权限修复

任务 `907dfcc3d6db489a9ca531c091eb8096`，关联复审 `b42e0c7727104b0c839d72a8e6b843a6`。验证基于 `2e458b0` 和接手时的他方未提交改动，包含内部路由中间件。

## 改动

- `Source/PuddingHost/Connectors/{WebhookConnector,WebSocketConnector}.cs` 与 `Source/PuddingHost/Controllers/{WebhookController,WebSocketController}.cs` 强制校验独立 Webhook 密钥和唯一签名头，按原始 UTF-8 正文验签，限制 1 MiB，只透传会话提示。WebSocket 升级前检查来源及登录主体，连接期间固定身份。
- `Source/PuddingPlatform/Controllers/Api/` 下的 `KeyVaultController.cs`、`AppRoleApiController.cs`、`ChannelProviderApiController.cs`、`SkillPackageApiController.cs` 限管理员。首次上传和更新均校验版本路径段。`SkillHubController.cs` 的五项写操作限管理员或已通过专用认证的机器。
- `Source/PuddingPlatform/Services/ApiSurfacePolicy.cs` 将密钥库列为内部路由，来源 IP 缺失按外部处理。默认仅允许本机直连管理员访问密钥管理页的数据接口。
- `Source/PuddingPlatform/Controllers/Api/ToolApprovalAdminApiController.cs` 按已有记录和目标工作区分别检查管理权限，全局规则限管理员。
- 测试位于 `Tests/PuddingHost.Tests/Hosting/{ApiBoundaryTests,ConnectorSecurityTests}.cs` 与 `Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Controllers/Api/ToolApprovalAdminApiControllerTests.cs`。

## 验证与留项

按顺序执行以下命令。宿主定向 24/24，平台定向 44/44。宿主全量 582/586。用改动前的暂存区导出隔离副本并补齐本地 GM 子模块后复跑两组用例，4/8 通过，其余 4 项与全量失败清单一致。

```powershell
dotnet test Tests/PuddingHost.Tests/PuddingHost.Tests.csproj --artifacts-path ".work/p0-security/20261225-1628/out" --no-restore --nologo -p:CollectCoverage=false --filter "FullyQualifiedName~ApiBoundaryTests|FullyQualifiedName~ConnectorSecurityTests" --results-directory ".work/p0-security/20261225-1628/host-focus" > .work/p0-security/20261225-1628/host-focus.log 2>&1
dotnet test Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj --artifacts-path ".work/p0-security/20261225-1628/out" --no-restore --nologo --filter "FullyQualifiedName~ToolApprovalAdminApiControllerTests|FullyQualifiedName~ControllerAuthorizationAndBruteForceTests|FullyQualifiedName~WorkspaceRouteAuthorizationFilter|FullyQualifiedName~SkillHub|FullyQualifiedName~KeyVault" -p:CollectCoverage=false --results-directory ".work/p0-security/20261225-1628/platform-results" > .work/p0-security/20261225-1628/platform-focus.log 2>&1
dotnet test Tests/PuddingHost.Tests/PuddingHost.Tests.csproj --artifacts-path ".work/p0-security/20261225-1628/out" --no-restore --nologo -p:CollectCoverage=false --results-directory ".work/p0-security/20261225-1628/host-results" --no-build > .work/p0-security/20261225-1628/host-final.log 2>&1
dotnet test ".work/p0-security/20261225-1628/base/Tests/PuddingHost.Tests/PuddingHost.Tests.csproj" --artifacts-path ".work/p0-security/20261225-1628/base-out" -p:CollectCoverage=false --nologo --filter "FullyQualifiedName~ExternalAgentBindingsControllerTests|FullyQualifiedName~PuddingDataRootSecurityBootstrapTests" > .work/p0-security/20261225-1628/base-host2.log 2>&1
```

在独立本地分支 `fix/p0-security-907dfcc3` 复跑宿主 24/24、平台 39/39。该分支以原有两个入口控制器、路由策略和中间件的暂存内容为本地对照基线，不包含他方未提交的 5 个平台安全用例。集成时只取修复提交，保留原有中间件。

```powershell
dotnet test ".work/p0-security/20261225-1628/review/Tests/PuddingHost.Tests/PuddingHost.Tests.csproj" --artifacts-path ".work/p0-security/20261225-1628/review-out" --nologo -p:CollectCoverage=false --filter "FullyQualifiedName~ApiBoundaryTests|FullyQualifiedName~ConnectorSecurityTests" --results-directory ".work/p0-security/20261225-1628/review-host" > .work/p0-security/20261225-1628/review-host.log 2>&1
dotnet test ".work/p0-security/20261225-1628/review/Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj" --artifacts-path ".work/p0-security/20261225-1628/review-out" --nologo --filter "FullyQualifiedName~ToolApprovalAdminApiControllerTests|FullyQualifiedName~ControllerAuthorizationAndBruteForceTests|FullyQualifiedName~WorkspaceRouteAuthorizationFilter|FullyQualifiedName~SkillHub|FullyQualifiedName~KeyVault" -p:CollectCoverage=false --results-directory ".work/p0-security/20261225-1628/review-platform" > .work/p0-security/20261225-1628/review-platform.log 2>&1
```

未修改原有 JWT 引导测试中的凭据引用问题及外部智能体绑定测试中的工作区授权预期。未部署或重启。初始化隔离、会话吊销、限流、其余内部路由、出站地址校验与 P2 加固仍待后续任务处理。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
