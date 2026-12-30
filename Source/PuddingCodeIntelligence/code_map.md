# PuddingCodeIntelligence CodeMAP
> 源指纹: Source/PuddingCodeIntelligence/**=27-feca3dfc92a2 · 条目数: 20 · 最近整理: 2026-10-24

> 代码语言智能：**生产与消费**（语言索引器 · outliner · LSP · 查询 facade）
> 边界（ADR-089 §2.1）：本工程 → `PuddingCodeIndex`（单向 `ProjectReference`）；索引产物维护（契约/存储/变更捕获/调度/范围解析）已迁至 `Source/PuddingCodeIndex`。本工程**不得被** `PuddingCodeIndex` 引用。
> 历史变更与门禁记录已迁至 [`Docs/00_changelog/2026Year/10/2026-10-02-PuddingCodeIntelligence-code_map迁出的变更记录.md`](../../Docs/00_changelog/2026Year/10/2026-10-02-PuddingCodeIntelligence-code_map迁出的变更记录.md)。本文件只保留索引，不再追加日志。

## 语言索引器（生产侧）

| 目录 | 语言 | 说明 |
|------|------|------|
| `CSharp/` | C# | `RoslynCSharpIndexer`（`ICodeIndexer` + `ICodeIndexFileUpdater` + **`ICodeIndexFileBatchUpdater`**）· `RoslynSymbolId` · `RoslynWorkspaceBootstrapper`（MSBuild 注册回退：`RegisterDefaults` 挑不到版本不高于运行时的 SDK 时，放开运行时版本限制取已装最高 SDK）· `ProjectOpenPlanner`（显式打开前去重 + 剔除已作为依赖装载项，避免白做的 MSBuild 评估） |
| `TypeScript/` | TypeScript | `TypeScriptIndexer`（`ICodeIndexer` + `ICodeIndexFileUpdater` + **`ICodeIndexFileBatchUpdater`**）· `TypeScriptFileOutliner`；批量路径：一次项目级提取进程、逐文件 payload、只读投影、`NotApplicable`/`Retryable` 路由与 `SessionKey` 退化置空 （见下「关键语义」） |
| `Python/` | Python | `PythonIndexer`（`ICodeIndexer` + `ICodeIndexFileUpdater` + **`ICodeIndexFileBatchUpdater`**）· `PythonFileOutliner`；批量路径与 TS 同形状：一次项目级提取、只读投影、`SessionKey` 退化置空 （见下「关键语义」） |
| `Cpp/` | C++ | outliner |
| `Json/` | JSON | outliner |
| `Yaml/` | YAML | outliner |
| `Markdown/` | Markdown | outliner |
| `PowerShell/` | PowerShell | outliner |
| `Bicep/` | Bicep | outliner |
| `Extractors/` | 资产 | 提取器脚本资产（TS/Python）的**归属与解析基准**（程序集目录 · fail-closed） |

## 语言索引器表「说明」列·关键语义（逐字原文）

> 下列为 `## 语言索引器（生产侧）` 表「说明」列的**逐字原文**（行序与本表一致）；表内已缩为语义摘要，并以 `（见下「关键语义」）` 指回本段。

- `TypeScript/`
  `TypeScriptIndexer`（`ICodeIndexer` + `ICodeIndexFileUpdater` + **`ICodeIndexFileBatchUpdater`**）· `TypeScriptFileOutliner`。**批量路径**（2026-10-02）：一个批次只跑**一次**项目级提取进程，逐文件产出 payload、**不写索引**；非 TS/JS 与噪声路径 ⇒ `NotApplicable`；工程根缺失 / Node 不可用 / 资产缺失 ⇒ `Retryable`；
  项目模式没覆盖的路径退化逐文件提取并把 `SessionKey` 置空（如实反映「这一批没有复用同一快照」）。**投影函数只读**：清旧符号的责任在 `IndexWorkspaceAsync` 调用方（`ClearProjectModeFilesAsync`）——只读投影是批量接缝复用同一投影的前提
- `Python/`
  `PythonIndexer`（`ICodeIndexer` + `ICodeIndexFileUpdater` + **`ICodeIndexFileBatchUpdater`**）· `PythonFileOutliner`。**批量路径**（2026-10-02，与 TS 同形状）：一个批次只跑**一次**项目级提取进程、逐文件 payload、**不写索引**；非 `.py` 与噪声 ⇒ `NotApplicable`；根缺失 / Python 不可用 / 资产缺失 ⇒ `Retryable`；未覆盖路径退化逐文件并把 `SessionKey` 置空。
  投影同样只读（清旧符号由 `ClearProjectModeFilesAsync` 负责）


## 消费侧

| 文件 | 用途 |
|------|------|
| `CSharp/RoslynCSharpIndexer.cs` | C# 索引器：旧接缝自写库 + `UpdateFilesAsync` 批量只读接缝 （见下「关键语义」） |
| `TypeScript/TypeScriptIndexer.cs` | TypeScript/JavaScript 索引器：批量只读投影 + 路由 / 退化 （见下「关键语义」） |
| `Services/CodeQueryService.cs` | 代码查询服务（只读索引）；`Message` 取自注册记录 `StatusMessage` |
| `Services/FileOutlinerRegistry.cs` | 文件大纲注册（按扩展名派发） |
| `Lsp/IndexBasedLanguageServerService.cs` | 基于索引的 LSP 视图（hover / definition / references） |
| `Lsp/NoOpLanguageServerService.cs` | 空实现 |
| [代码智能端口](../PuddingRetrieval.Contracts/CodeIntelligence/) | 查询、大纲、摘要与目录树的共享契约 |
| [大纲](Services/CodeOutlineService.cs) · [摘要](Services/CodeSummaryService.cs) · [项目地图](Services/CodeProjectMapService.cs) | 使用 Roslyn 获取结构化结果，工具负责展示 |
| `Contracts/ILanguageServerService.cs` + `Contracts/LanguageServerContracts.cs` | LSP 契约 |
| `DependencyInjection.cs` | `AddPuddingCodeIntelligence()` 组合根 + D4 源维护链 / 驱动开关 （见下「关键语义」） |

## 消费侧表「用途」列·关键语义（逐字原文）

> 下列为 `## 消费侧` 表「用途」列的**逐字原文**（行序与本表一致）；表内已缩为语义摘要，并以 `（见下「关键语义」）` 指回本段。

- `CSharp/RoslynCSharpIndexer.cs`
  C# 语言索引器。**两条路径分工**：`IndexWorkspaceAsync`/`IndexFileAsync`（旧接缝，自己写库）；**`UpdateFilesAsync` 批量接缝**（2026-10-02）：**一个批次只打开一次工程/编译快照**，逐文件提取后以 `CodeFileIndexPayload` 返回，**不写任何索引**（由调用方经 `ReplaceFilesAsync` 与源指纹同事务提交）。路由：非 `.cs`/噪声路径/不在已加载工作区 ⇒ `NotApplicable`；工程根缺失、工作区打不开、
  单文件提取抛错 ⇒ `Retryable` 带路径级原因（按退避重试，不升级整仓）。语义差异（消失/签名变化）**不在这里算**（需要上次已提交符号，由调用方用自己的持久状态 + `CodeFileSemanticDiff` 得出）。构造器可注入 workspace opener（默认 `RoslynWorkspaceBootstrapper`），使「批内只打开一次工程」可被测试断言
- `TypeScript/TypeScriptIndexer.cs`
  TypeScript/JavaScript 语言索引器。**批量路径**：一次项目级提取进程覆盖整批（桩提取器计数用例锁定）、只读投影、`NotApplicable`/`Retryable` 路由、`SessionKey` 在退化时置空；全量/逐文件路径行为未改动
- `DependencyInjection.cs`
  `AddPuddingCodeIntelligence()` 组合根（同时注册 `PuddingCodeIndex` 侧实现：scheduler · scope registry/resolver · project registry · workspace resolver · root detector · `ICodeIndexer`）。**D4 源维护链（2026-10-02）**：忽略规则（`WorkspaceCodeSourceIgnoreRules`）· `ICodeSourceScanner`（`FileSystemCodeSourceScanner`）·
   `CodeSourceScanService` · `CodeSourceFingerprintReader` · 能力端口（`ICodeSourceMaintenanceStore` / `ICodeGraphDependencyQuery` 指向**同一个** `ICodeIndexStore`；批量接缝在协调器工厂里**安全探测** `ICodeIndexer`，替换索引器的宿主/测试不会因此解析失败）· `CodeSourceMaintenanceCoordinator` · `ICodeSourceConsumerInputProvider`。**驱动开关**：
  `CodeIndexMaintenanceOptions.SourceMaintenance` 默认 `Legacy`（旧逐文件路径，运行行为未变）；设为 `Coordinator` 才启用新链


## 已迁出（→ `Source/PuddingCodeIndex`，切片 1）

`Services/`：`CodeIndexScheduler` · `CodeIndexScopeRegistry` · `CodeIndexScopeResolver` · `CodeProjectRegistry` · `CodePathIdentity` · `IndexExcludePatterns` · `DefaultCodeWorkspaceResolver` · `DefaultProjectRootDetector`
`Services/CodeIndex/`：U3-A 6 文件（`IndexChange` · `CodeIndexScopeState` · `CodeIndexChangeQueue` · `CodeIndexChangeBatch` · `CodeIndexWatcher` · `CodeIndexChangeCoalescer`）
`Storage/`：`SqliteCodeIndexStore`
`Contracts/`：索引契约（`CodeFileRecord` · `CodeIndex*` · `CodeSymbol*` · `CodeReferenceRecord` · `CodeRelation*` · `CodeWorkspaceDescriptor` · `ICodeIndex*` · `ICodeProjectRegistry` · `ICodeWorkspaceResolver` · `ICodeProjectRootDetector` · `CodeProject*`）

详见 `../PuddingCodeIndex/code_map.md`。

## 测试

`../../Tests/Pudding.CodeIntelligence.Tests/PuddingCodeIntelligence/` — 语言索引器 / outliner / LSP + 索引侧测试（索引测试见 Pudding.Retrieval.Tests）

---
