---
title: 2026-12-28 消息接入和管理接口权限回归测试
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "复核 #430 既有修复，补测验签失败日志、歧义请求头、握手身份及管理接口的角色边界。"
categories: [docs, changelog]
tags: [security, webhook, websocket, authorization]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-25-p0-ingress-api-authorization.md, Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面复审报告.md]
related_files: [Tests/PuddingHost.Tests/Hosting/ApiBoundaryTests.cs, Tests/PuddingHost.Tests/Hosting/ConnectorSecurityTests.cs]
slug: changelog-2026-12-28-430-ingress-security-regression
draft: false
---

# 2026-12-28 消息接入和管理接口权限回归测试

任务 #430（`907dfcc3d6db489a9ca531c091eb8096`）。在 `bb56017` 上按[复审报告](../../../09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面复审报告.md)复核了[原修复](2026-12-25-p0-ingress-api-authorization.md)。Webhook、WebSocket、KeyVault、管理角色、SkillHub 写权限、技能包版本、内部路由空 IP 和审批规则归属均已落实。保留现有生产实现与前端调用契约。

## 新增覆盖

- `Tests/PuddingHost.Tests/Hosting/ConnectorSecurityTests.cs` 验证 Webhook 签名不匹配时日志和诊断不回显密钥、请求签名或计算签名，两种签名头同时出现时在读正文前拒绝。WebSocket 拒绝重复 Origin、未经认证的身份和缺少有效用户标识的身份。
- `Tests/PuddingHost.Tests/Hosting/ApiBoundaryTests.cs` 补齐角色详情、技能包详情和元数据更新。22 条管理路由均检查匿名、普通用户、管理员及仅携带 SkillHub 机器凭据的结果。测试服务器在授权通过后返回 204，不调用管理业务写入。

## 验证

首轮构建缺少 GM 子模块。按仓库锁定提交 `ae0ca44` 初始化后，宿主定向测试从 27/27 增至 33/33，平台定向测试 76/76，均无跳过。

```powershell
dotnet test Tests/PuddingHost.Tests/PuddingHost.Tests.csproj --artifacts-path temp/build/430 --nologo -m:4 --no-restore -p:CollectCoverage=false --filter 'FullyQualifiedName~ApiBoundaryTests|FullyQualifiedName~ConnectorSecurityTests|FullyQualifiedName~WebhookConnectorOutboundTests' > .work/430/review/host.log 2>&1
dotnet test Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj --artifacts-path temp/build/430 --nologo -m:4 -p:CollectCoverage=false --filter '(FullyQualifiedName~ControllerAuthorizationAndBruteForceTests|FullyQualifiedName~ToolApprovalAdminApiControllerTests|FullyQualifiedName~WorkspaceRouteAuthorizationFilter|FullyQualifiedName~KeyVault|FullyQualifiedName~SkillHub|FullyQualifiedName~SkillPackage)&TestCategory!=Live' > .work/430/review/platform.log 2>&1
```

本卡范围内无待补的生产改动。未部署或重启，未验证实际反向代理配置。复审报告中的其他 P1/P2 议题（如代理信任配置、请求查询串脱敏）需按对应任务单独复核。
