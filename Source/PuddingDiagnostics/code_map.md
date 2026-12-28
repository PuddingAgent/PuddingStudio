# PuddingDiagnostics 代码地图（可诊断基础设施叶子组件）
> 源指纹: Classification/**=2-488b6310d9d3, Contracts/**=6-970bab5942af, Presentation/**=2-e895a427b2b6, Projection/**=2-de6c6c18c00a, Query/**=1-8e7b124d7cd9, Redaction/**=1-5cc0303e707d, Scenarios/**=2-3f2015383654, *.csproj=1-30a46260201b · 条目数: 30 · 最近整理: 2026-10-21

> 定位：把「为什么这次调用失败」变成**可计算、可断言、可复现**的事实。设计见
> [`Docs/12_features/可诊断基础设施设计-2026-10-07.md`](../../Docs/12_features/可诊断基础设施设计-2026-10-07.md)；
> 交付状态按 [`组件化交付规程`](../../Docs/10_conventions/组件化交付规程.md) S1–S5 记录在该设计文档 §7。

## 1. 组件定位与边界（不可协商）

| 项 | 取值 |
|---|---|
| 程序集 | `PuddingDiagnostics`（`PuddingCode.Diagnostics` 命名空间族） |
| 依赖 | `ProjectReference = 0`、`PackageReference = 0`；只用 BCL |
| 允许的 BCL 面 | 含 `System.Net.Http` / `System.Net.Sockets` / `System.Security.Authentication` —— 分类器必须识别 `HttpRequestException`、`SocketException`、`HttpIOException`、`AuthenticationException` |
| 禁止 | 任何 Pudding 程序集、Serilog、EF Core、ASP.NET、DI 容器、测试框架；不读配置、不写文件/库/日志、不建连接 |
| 边界判据 | `PuddingDiagnosticsTests/ComponentBoundaryTests`（探测器自检 + csproj 反读 + 源码/程序集/依赖闭包三类扫描）；临时加反向引用即取红 |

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

## 4. 测试

| 工程 | 覆盖 |
|---|---|
| `Tests/Pudding.Components.Tests/PuddingDiagnostics/` | 30 例：场景对照表全量、事故复刻（含证据字段）、指纹锚定、无阶段信号时的诚实兜底、增量后禁止重试、码表漂移、脱敏与证据预算、事故投影、界面呈现与复制现场（标题友好性/未知码原码/定位四件套/JSON 稳定性/截断/不泄露密钥）、S1–S4 边界断言（含探测器自检与取红） |

## 5. 消费方（接入进度）

| 消费方 | 状态 |
|---|---|
| `Source/PuddingCore` 网关族（openai/responses/anthropic） | ✅ 已接入（Stage 3）：`LlmCallDiagnosticsScope` 记录请求体字节数 / 真实派发次数 / 失败阶段；体积闸门置 `provider.request_too_large` |
| `Source/PuddingRuntime`（`DirectLlmClient` / `AgentExecutionService`） | ✅ 已接入（Stage 3+4a）：采集与投影/导出已交付，明细见 §5.1 |
| `Source/PuddingPlatform`（事实落库/投影/API/诊断包） | 待接入（Stage 4）：`cause_*` / `request_bytes` 目前进 `metadata_json`，尚无索引列 |
| `Source/PuddingHost`（组合根装配、日志路由） | 待接入（Stage 3/4） |
| `Source/PuddingPlatformAdmin`（按码本地化 + 复制/下载） | 🟡 部分接入（Stage 4-b）：明细见 §5.1 |

### 5.1 消费方接入明细（上表「状态」列被缩短，下列原文逐字保留）

- `Source/PuddingRuntime`：✅ 已接入（Stage 3+4a）：采集（作用域 + 唯一出口分类 + 因果码挂载到异常）与**投影/导出**（`TerminalDiagnosticExport`：终态 DTO 带 `CauseCode/CauseTitle/CauseShortCause/RemediationHint/EvidenceJson/ReportText/ReportJson`，markdown 首屏给标题与大概原因，`done` 帧带扁平因果键）；`ChatAsync` 作用域与多次尝试明细待做
- `Source/PuddingPlatformAdmin`：🟡 部分接入（Stage 4-b）：错误卡读后端 `causeTitle/causeShortCause/causeCode/causePhase/retryable/remediationHint` 呈现标题与大概原因；「复制诊断信息」按钮复制**完整现场**（优先后端 `reportText`/`reportJson`，缺失时本地兜底文本）；版本 `6.4.0`。待做：把 `reportText/reportJson` 经 SSE 带进 `turnOutcome`，以及产物部署并核对页角徽标
