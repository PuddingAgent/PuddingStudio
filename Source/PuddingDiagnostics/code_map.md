# PuddingDiagnostics 代码地图（可诊断基础设施叶子组件）

> 定位：把「为什么这次调用失败」变成**可计算、可断言、可复现**的事实。设计见
> [`Docs/12_features/可诊断基础设施设计-2026-10-07.md`](../../Docs/12_features/可诊断基础设施设计-2026-10-07.md)；
> 组件交付遵循 [`组件化交付规程`](../../Docs/10_conventions/组件化交付规程.md)。

## 1. 组件定位与边界（不可协商）

| 项 | 取值 |
|---|---|
| 程序集 | `PuddingDiagnostics`（`PuddingCode.Diagnostics` 命名空间族） |
| 依赖 | `ProjectReference = 0`、`PackageReference = 0`；只用 BCL |
| 允许的 BCL 面 | 含 `System.Net.Http` / `System.Net.Sockets` / `System.Security.Authentication` —— 分类器必须识别 `HttpRequestException`、`SocketException`、`HttpIOException`、`AuthenticationException` |
| 禁止 | 任何 Pudding 程序集、Serilog、EF Core、ASP.NET、DI 容器、测试框架；不读配置、不写文件/库/日志、不建连接 |
| 边界判据 | [组件边界测试](../../Tests/Pudding.Components.Tests/PuddingDiagnostics/PuddingDiagnosticsBoundaryTests.cs) 检查项目引用、源码、程序集和依赖闭包 |

## 2. 关键概念

| 概念 | 权威位置 | 要点 / 不变量 |
|---|---|---|
| 稳定因果码 | `Contracts/DiagnosticCauseCode.cs` | 跨层契约；`local.context_compaction_required` 表示文本预算未满足且尚未发送；新增码必须同时补目录条目与「场景 → 期望码」用例 |
| 码表目录 | `Contracts/DiagnosticCause.cs`（`DiagnosticCauseCatalog`） | 码 → 可重试性 + 中文用户消息 + 处置建议；未登记码（如 `vision.*` 透传）走诚实兜底，不猜语义 |
| 失败阶段 | `Contracts/DiagnosticPhaseKind.cs` | Build/Serialize/RequestUpload/AwaitResponseHeaders/ReadResponseStream/Persist/Queued；线路字符串由用例锁死 |
| 因果分类 | `Classification/LlmFailureClassifier.cs` | 纯函数。判定顺序为透传码 → 本机出站拒绝 → 取消 → 看门狗超时 → HTTP/传输/协议 → 兜底。`Retryable` 已结合「是否产出增量」（Docs/08 §7.9） |
| 异常链与帧指纹 | `Classification/ExceptionChainInspector.cs` | 展开内因链、取 socket 错误码 / `HttpRequestError`；`DefaultUploadFrames` 是 2026-10-07 实测帧名（有断言锚定） |
| 有界证据 | `Contracts/DiagnosticEvidence.cs` | ≤32 键、单值 ≤512 字符、总量 ≤8 KiB；触顶写 `evidence_truncated=true`；键与输出 ordinal 排序 |
| 写入期脱敏 | `Redaction/DiagnosticEvidenceRedactor.cs` | 键名**子串**匹配（修既有整串相等的穿透）、值形态检查、URL query 剥离；所有证据值必经此处。类型名刻意避开既有 `DiagnosticRedactor`：`PuddingCode.Diagnostics` 命名空间已被 PuddingCore 的 DTO 占用，重名会让同时 import 两个命名空间的消费方编译失败（实测 `PuddingHost` CS0104） |
| 事故投影 | `Projection/IncidentProjector.cs` + `Projection/DiagnosticFact.cs` | 事实 → `IncidentView`（尝试明细 / 根因 / 阶段 / 体积 / 结论句 / 证据定位）；无证据时报 unknown 而不是 healthy |
| 查询契约 | `Query/DiagnosticFactQuery.cs` | 过滤维度 + 分页 + **显式截断标记**（修既有「Limit 静默 clamp 后当时间窗结论」） |
| 界面呈现 | `Presentation/ErrorPresentation.cs` | 标题/大概原因/严重度/可重试/建议动作/原码；上下文保护保留分类器的具体阈值原因；标题禁出现异常类型名与英文原文，未知码原样显示 |
| 复制现场 | `Presentation/DiagnosticReportDocument.cs` | 版本化 schema + 本地/UTC 捕获时间 + errorId/traceId/turnId/sessionId + 因果码/阶段 + 已记录的尝试明细 + 证据（含异常链）+ 日志定位提示；可重试性沿用分类证据，失败终态不覆盖它；`RenderText()` 人读、`RenderJson()` 机器读；64 KiB 显式截断 |
| 故障场景资产 | `Scenarios/FaultScenarios.cs` | 「注入的失败 → 期望结论」对照表；新增码缺场景即取红 |

## 3. 关键文件

| 文件 | 用途 |
|---|---|
| `PuddingDiagnostics.csproj` | 叶子工程（0 引用）；注释写清与 `PuddingVectorIndex` 不同的边界理由 |
| `Contracts/DiagnosticCause.cs` | `DiagnosticCause` / `DiagnosticCauseDescriptor` / `DiagnosticCauseCatalog` |
| `Contracts/DiagnosticContext.cs` | 分类器输入（提供者/模型/尝试/阶段提示/耗时/体积/取消与超时标志/透传码） |
| `Contracts/IDiagnosticCauseClassifier.cs` | 分类器契约（实现必须是纯函数） |
| `Classification/LlmFailureClassifier.cs` | LLM 调用链分类器（生产用 `Default`，测试可注入帧指纹） |
| `Redaction/DiagnosticEvidenceRedactor.cs` · `Contracts/DiagnosticEvidence.cs` | 脱敏与证据预算 |
| `Projection/*` · `Query/*` · `Scenarios/*` · `Presentation/*` | 诊断事实的投影与查询面 |

## 4. 出站地址拦截

[OutboundAddressBlockedException](Contracts/OutboundAddressBlockedException.cs) 只保留诊断所需的地址信息。[分类器](Classification/LlmFailureClassifier.cs) 从异常链识别该异常，归入 `local.outbound_address_blocked`，阶段为 `Build`，不可重试。

| 异常字段 | [证据键](Contracts/DiagnosticEvidence.cs) | 语义 |
|---|---|---|
| `PolicyName` · `RoutingPath` | `outbound_policy` · `outbound_path` | 生效策略与被拦截的路径，URL 预检为 `url_preflight` |
| `RuleCode` | `outbound_rule` | 细分原因，同时追加到分类规则 `local:outbound_address_blocked:<规则码>` |
| `ResolvedAddresses` | `outbound_resolved_ips` | 最多 8 个地址，显式代理路径记录代理的地址 |
| `ProxyEndpoint` | `outbound_proxy` | 仅协议、主机与端口，不含登录信息、路径或查询串 |
| `TargetHost` · `TargetPort` | `endpoint_host` 仅记录主机 | 端口保留在异常中，未单设证据键 |
| `RemediationHint` | 由 `DiagnosticCause` 承载 | 按规则给出处置建议 |

结构化拦截只保留策略生成的异常消息，避免外层异常带出代理凭据。空值不写入证据。只有消息的旧异常保留通用因果码与建议。

## 5. 消费入口与测试

- [网关调用现场](../PuddingCore/Observability/LlmCallDiagnosticsScope.cs) 记录请求体大小、派发次数和失败阶段。[运行时适配器](../PuddingRuntime/Services/LlmFailureDiagnostics.cs) 的 `MergeInto` 将上述五个 `outbound_*` 字段中的非空项透传到活动元数据。
- [终态导出](../PuddingRuntime/Services/Diagnostics/TerminalDiagnosticExport.cs) 提供原因、处置建议、证据和文本或 JSON 报告。排障见[常见症状](../../Docs/08_how_debuge/05-常见症状.md)。
- [组件测试](../../Tests/Pudding.Components.Tests/PuddingDiagnostics/) 覆盖场景与码表一致性、阶段判定、重试条件、证据预算与脱敏、事故投影、诊断报告和组件边界。
