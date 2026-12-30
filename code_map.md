# PuddingAgent 代码地图（根索引）

> 本文件是全仓**起始索引**（地图而非台账），遵循 [`Docs/10_conventions/code-map-规范-v3.md`](Docs/10_conventions/code-map-规范-v3.md)。过程日志写 [`Docs/00_changelog/`](Docs/00_changelog/README.md)，仓库规则见 [`Agents.md`](Agents.md)。

## 1. 项目定位

Pudding 是 Windows First 的 .NET 10 桌面智能助手与 IDE（六层记忆、Skill、子代理委派、潜意识后台管道）。

- **产品形态**：`PuddingDesktop.exe`（WinUI 3 Shell + WebView2 承载 Web UI）以子进程启动并监督独立 ASP.NET Core 后端（`core/PuddingAgent.exe --desktop-child`），并由独立守护进程 `PuddingDesktop.Guardian.exe` 负责编译、健康验收与回滚。
- **架构边界**：全部业务逻辑、Agent、Connector、数据库与 Runtime 位于 Core，不迁入 Shell；独立组件编译期强制单向依赖。

## 2. 多级目录索引（从这里下钻）

| 目录 | 定位 | 下一级索引 |
|------|------|------------|
| `build/` | [Directory.Build.targets](Directory.Build.targets) 导入的 Source 分层、引用闭包与豁免检查 | [分层门禁规程](Docs/10_conventions/Source工程分层门禁.md) |
| `Source/` | 全部生产工程、领域组件与前端工作台（主解清单见 [`PuddingAgentNetwork.slnx`](PuddingAgentNetwork.slnx)） | [Source/code_map.md](Source/code_map.md) |
| `Tests/` | 单元与集成测试、夹具、端到端脚本和[手工探针](PuddingProbes.slnx) | [Tests/code_map.md](Tests/code_map.md) |
| `Samples/` | 离线 SDK 消费示例与只读插件示例 | [Samples/code_map.md](Samples/code_map.md) |
| `Tools/` | 开发调试（`dev-up.py`）、文档门禁、诊断与运维工具 | [Tools/code_map.md](Tools/code_map.md) |
| `TestScripts/` | 门禁、部署/Guardian、浏览器/桌面/检索验收脚本 | [TestScripts/code_map.md](TestScripts/code_map.md) |
| `Docs/` | 架构 ADR、设计方案、运行手册、调试手册与修改日志 | [Docs/README.md](Docs/README.md) |

## 3. 核心主干直达入口

| 模块 | 职责 | 地图入口 |
|------|------|----------|
| Desktop Shell | WinUI 3 窗口、系统托盘、WebView2 宿主与 Core 子进程监督 | [PuddingDesktop](Source/PuddingDesktop/code_map.md) |
| Guardian | 独立 BCL 守护进程：本地 HTTP 构建/重启、健康探针与程序集回滚 | [PuddingDesktop.Guardian](Source/PuddingDesktop.Guardian/code_map.md) |
| Core 入口薄壳 | `Program.cs`：Console 与 DesktopChild 两种启动模式分派 | [PuddingAgent](Source/PuddingAgent/code_map.md) |
| Core 组合根 | HTTP 宿主、本机控制面、Browser Bridge、渠道连接器与存储治理装配 | [PuddingHost](Source/PuddingHost/code_map.md) |
| Agent 运行时 | Agent Loop、上下文管线、工具系统与审批、子代理、后台学习 | [PuddingRuntime](Source/PuddingRuntime/code_map.md) |
| 智能体 Hub | 工作区回合授权、收件箱及 CLI 通道契约 | [Hub](Source/PuddingAgentHub/code_map.md) |
| 平台 API、业务与持久层 | HTTP 接口、调度、EF Core + SQLite | [Api](Source/PuddingPlatform.Api/code_map.md) · [PuddingPlatform](Source/PuddingPlatform/code_map.md) · [Persistence](Source/PuddingPlatform.Persistence/code_map.md) |
| 跨层契约核心 | 跨层抽象接口、领域模型、Goal/Task/Observability/Security 契约 | [PuddingCore](Source/PuddingCore/code_map.md) |
| Web 前端工作台 | React 19 + Ant Design Pro 管理与 Chat 工作台（构建部署至 `wwwroot/admin`） | [PuddingPlatformAdmin](Source/PuddingPlatformAdmin/code_map.md) |
| 记忆引擎 | Library/Book/Chapter 记忆库、FTS5 与潜意识检索 | [PuddingMemoryEngine](Source/PuddingMemoryEngine/code_map.md) |
| LLM 网关 | OpenAI / Responses / Anthropic 三协议统一适配 | [PuddingGateway](Source/PuddingGateway/code_map.md) |

## 4. 关键跨项目链路

| 链路 | 路径 | 要点 |
|------|------|------|
| 启动与守护 | `Guardian` → `PuddingDesktop` → `PuddingAgent` → `PuddingHost` | Shell 点火 Core（`STARTING` → `/health/ready` → `READY`）；变更经 `bootstrap_reboot` 交 Guardian 验收/回滚 |
| 前台对话执行 | `PuddingPlatformAdmin` → `PuddingPlatform.Api` → `PuddingPlatform` → `PuddingRuntime` → `ILlmGatewayFactory`（Host 注入 `PuddingGateway`） | Canonical Turn 受理 → `ContextPipeline` 组装与围栏 → Agent Loop 流式/非流式执行 → 事件投影回前端 |
| 调度与目标续行 | `PuddingPlatform/Services/Scheduling` → `Goals` → `Runtime` | Task 自动派发、Goal 持久续行与工作单元预算冻结，单写者 CAS |
| 能力通道与浏览器 | `PuddingRuntime` → `PuddingHost` ⇄ `Pudding.DesktopService` → `PuddingBrowser.*` | 协议隔离在 `Pudding.Contracts` / `Pudding.Rpc.Protocol`；Snapshot ref 绑定 `PageVersion` |
| 代码索引与检索 | `PuddingCodeIndex` / `PuddingCodeIntelligence` / `PuddingFullTextIndex` → `PuddingRetrieval` | 索引组件不反向引用语言智能层（编译期强制） |
| 运行时工具插件 | `PuddingRuntime` → `Pudding.ToolPlugins.Runtime` → `Worker` | 独立进程装载插件 DLL，按工作区/Agent/会话授权挂载 |

## 5. 关键文档与常用入口

- **规则与目录**：[`Agents.md`](Agents.md) · [`Docs/README.md`](Docs/README.md) · [`Docs/10_conventions/组件化交付规程.md`](Docs/10_conventions/组件化交付规程.md) · [`Docs/08_how_debuge/README.md`](Docs/08_how_debuge/README.md)
- **架构总览与基线**：[`Docs/07_architecture/架构.md`](Docs/07_architecture/架构.md) · [`Docs/07_architecture/README.md`](Docs/07_architecture/README.md)（ADR 全表）· [`Docs/13_runbooks/Desktop-Guardian.md`](Docs/13_runbooks/Desktop-Guardian.md)
- **运行数据目录**：`D:\data`（`<DataRoot>/config/system.json`、`llm.providers.json`、`security.json`、`search.providers.json`）与 `DesktopHome/desktop.json`
- **常用开发命令**：`dotnet build PuddingRuntime --no-restore` · `python dev-up.py --status` · `cmd /c Tools\Dev\build-all-tests.cmd`
