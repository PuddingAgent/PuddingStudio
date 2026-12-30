---
title: DeepSeek Responses 响应头前断连恢复
author: hyfree
date: 2026-12-22
last_reviewed: 2026-12-30
status: archived
description: "让实际使用的 Responses 流式请求在响应头前断开后协商 HTTP/2，并结清每次发送的预算记录。"
categories: [docs, changelog]
tags: [llm, deepseek, responses, diagnostics]
related_docs: [Docs/08_how_debuge/06-延迟问题定位.md, Docs/08_how_debuge/09-测试诊断与门禁.md]
related_files: [Source/PuddingCore/Abstractions/IHttpVersionedLlmGateway.cs, Source/PuddingGateway/Llm/OpenAiLlmGateway.cs, Source/PuddingGateway/Llm/ResponsesLlmGateway.cs, Source/PuddingRuntime/Services/DirectLlmClient.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/LlmStreamObservabilityTests.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/TransportAttemptBudgetTests.cs, Tests/Pudding.Core.Tests/PuddingCore/ResponsesLlmGatewayTests.cs]
slug: changelog-deepseek-responses-retry-2026-12-22
draft: false
---

# DeepSeek Responses 响应头前断连恢复

关联错误 `llm-193f80ee416241f0a413e3004df22d90`。08:00 的 DeepSeek Flash 请求使用 `protocol=responses`。原版只给 Chat Completions 启用协议重试，实际两次重试均为 `preferHttp2=false`，三次均未收到响应头。原始连接被哪一段链路关闭仍未确定。

- `Source/PuddingCore/Abstractions/IHttpVersionedLlmGateway.cs` 为支持按次指定 HTTP 版本的网关提供共同接口。由 `Source/PuddingRuntime/Services/DirectLlmClient.cs` 在原重试预算内选择协议。官方 HTTPS 标准端口、无增量和响应头前断连的限制保持不变。
- `Source/PuddingCore/Core/OpenAiLlmGateway.cs` 和 `ResponsesLlmGateway.cs` 实现该接口。Responses 的首次发送与文件引用重建使用同一发送逻辑。收到响应头前异常退出时，将对应尝试的用量记为未知，保留原异常。
- `Tests/Pudding.Core.Tests/` 和 `Tests/Pudding.RuntimePlatform.Tests/` 覆盖两个接口、重建、域名限制、重试上限、部分输出和发送次数。排查步骤见[延迟问题定位](../../../08_how_debuge/06-延迟问题定位.md)。

旧实现复现 4 项失败，修改后定向测试 53/53 通过。本机 TLS 服务在接收 282 条合成消息和 71 个工具的 823594 字节请求后关闭 HTTP/1.1 连接。第二次沿用 /responses 路径，HTTP/2 收到相同正文并只输出一次 OK。官方 /responses 无密钥探测分别协商到 HTTP/1.1 与 HTTP/2，均收到预期的 401。未重放原消息，未用真实账号做线上推理验证。

Windows 拒绝 VSTest 访问父进程，按[测试诊断手册](../../../08_how_debuge/09-测试诊断与门禁.md)在隔离检出中使用 MSTest 和 xUnit 自身的运行器。Web API 13、Core 120、运行时 73 项全部通过。Host 全量 500 项中 499 通过，唯一失败 `BootstrappedSecurityJson_IsTheJwtConfigurationSource` 已在仓库基线中。提交时待 Pudding 重启复核。

## 2026-12-22 部署复核

Guardian 请求 `fbf3edd4388b4b48b79db0da2cd26fc2` 通过 `desktop` 整包更新重启 PuddingDesktop 和 Core。候选包使用隔离构建的 `86a4ff1` 和原桌面端、前端，校验 2331 个文件。08:21:13 进入 `healthy`，新进程均响应，`/health/ready` 与 `/admin/chat` 均返回 200。安装目录入口和关键程序集哈希与候选包一致。用部署后的程序集重复 823594 字节本机断连测试通过。

运行中的会话任务在关停时回到队列，08:20:53 自动恢复。前两轮真实 Responses 请求断连后记录 `preferHttp2=true`，分别在约 6.5 秒和 6.3 秒后收到工具调用，随后两轮正常完成。第 5 轮 212176 字节请求在两次等待响应头和一次上传阶段均断开，08:23:10 耗尽原重试预算。未手动重发用户消息。

本机无凭据大请求探测也遇到断开。Mihomo 将目标域名按直连规则转发，系统开启虚拟网卡，单独关闭探测客户端的 HTTP 代理仍不能排除虚拟网卡影响。212176 和 823594 字节合成负载在普通发送和每 8192 字节间隔 12 毫秒发送时均复现过失败。现有证据不能定位连接由哪一端关闭，连续断连风险仍在。

08:24:23 同一会话的新任务截至 08:28:20 已完成 7 轮。第 7 轮在响应头前断开和上传断开后，第 3 次发送获得工具调用，整轮耗时 60898 毫秒。这是单轮恢复证据，尚未确认该任务终态。未更改系统网络设置。已在[延迟问题定位](../../../08_how_debuge/06-延迟问题定位.md)补充逐轮核对和网络排查方法。文档元数据和链接检查覆盖 2577 个文档，无违规或失效链接。
