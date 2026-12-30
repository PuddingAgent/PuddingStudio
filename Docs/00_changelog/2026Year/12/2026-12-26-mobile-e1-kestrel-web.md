---
title: 2026-12-26 移动端 E1 服务端与 Web 联调
author: hyfree
date: 2026-12-26
last_reviewed: 2026-12-26
status: archived
description: "对齐移动端配对、扫码登录、审批卡片与实时通知，在隔离的 Kestrel HTTPS 和 WSS 上验证。"
categories: [docs, changelog]
tags: [mobile, sm2, kestrel, web]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-26-mobile-web-s2-ui-and-attention.md]
related_files: [Source/PuddingPlatform.Api/Controllers/Api/MobileAuthController.cs, Source/PuddingPlatform/Services/Mobile/AttentionWorker.cs, Source/PuddingPlatformAdmin/src/services/mobileApi.ts, Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/MobileAuthControllerTests.cs]
slug: changelog-mobile-e1-kestrel-web-2026-12-26
draft: false
---

# 2026-12-26 移动端 E1 服务端与 Web 联调

任务 #438_06（9af31dd51e9d4cde860029b7afcdae9f），接续 [Web S2](2026-12-26-mobile-web-s2-ui-and-attention.md)。基线 master 573bc75，未修改 Flutter 文件。

## 改动

- `Source/PuddingPlatform/Controllers/Api/MobileAuthController.cs` 和 `Services/Mobile/DeviceProof.cs` 统一配对与网页登录的 HTTPS 源地址，默认使用 https://pudding.morenote.top，优先使用管理员配置，不允许转发头覆盖地址。拒绝带路径、凭据、查询或片段的配置。补齐配对状态字段，核验显式声明的算法，按原始编码路径验签，排除查询参数。
- `Source/PuddingPlatform/Controllers/Api/AttentionController.cs` 和 `Services/Mobile/{MobileConnections,AttentionWorker}.cs` 在接受连接前确定聊天与任务事件起点，避免丢失首轮消息。任务确认和告警分别按确认单或告警编号消音，保留任务编号供跳转。
- `Source/PuddingCore/Platform/AgentProjectionDtos.cs`、`Source/PuddingPlatform/Services/AgentChat/AgentConversationProjectionService.cs` 及 `Source/PuddingPlatformAdmin/src/pages/chat/` 将临时放行权限与永久允许分开。无任务上下文时隐藏任务级选项。任务聊天保留已处理冲突详情。
- `Source/PuddingPlatformAdmin/package.json` 升至 6.103.4。账号安全页在核对码过期后停止授权，扫码登录防止并发兑换和重渲染丢失结果。后台校验对外地址和策略范围，移除无效的旧算法开关，部分看板请求失败时提示刷新。`src/services/mobileApi.ts` 处理手机返回的渠道数组和冲突来源。

## 验证

- `dotnet build Source/PuddingHost/PuddingHost.csproj --artifacts-path temp/build/mobile-e1 --nologo` 0 错误。三个测试项目使用 `dotnet test` 和 `-p:CollectCoverage=false` 定向执行，Web API 24/24、RuntimePlatform 23/23、Host 1/1 通过。
- 提交门禁额外覆盖 `Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/FakeLlmControllerTests.cs`。内存 TestServer 无回环地址，内部接口返回 403。该夹具改用真实回环 Kestrel，保留生产端的访问限制，独立复跑 5/5 通过。
- `Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/MobileAuthControllerTests.cs` 使用隔离数据、临时证书和真实 Kestrel。覆盖 65/33 字节公钥、Raw/DER、核对码、拒绝与吊销、轮换、签名请求、高危审批、扫码登录后的账号访问、工具发问与两端回答唤醒、重复提交冲突、CLI 临时放行与回收、热点晋升及规则命中、批量状态。WSS 验证提问、审批、任务、热点、聊天增量与完成、消音。工作流阻塞状态与聊天事件由测试构造。
- `pnpm run tsc`、`pnpm run jest --runInBand --silent`（10 个相关套件 82/82）、`pnpm run build` 和 chat-bundle-budget 通过。文档以 `py Tools/Docs/front_matter.py --check` 和 `py Tools/Docs/check_md_links.py` 检查，2705 份文档均通过，失效目标与锚点均为 0。

## 未完成与边界

未验证公网代理、真机生物识别、实际飞书投递或生产部署。联调使用模拟 App 请求的 .NET 客户端，未操作现用 Desktop/Core 和数据目录。
