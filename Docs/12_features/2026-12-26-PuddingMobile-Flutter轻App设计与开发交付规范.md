---
title: "PuddingMobile（Flutter 轻 App）产品设计、接口契约与外部 Codex 开发交付规范"
author: Antigravity
date: 2026-12-26
last_reviewed: 2026-12-30
status: active
description: "面向外部 Windows Codex 客户端的独立可施工设计规范：定义 Source/PuddingMobileApp Flutter 轻 App 的工程分层、技术栈、4 大核心界面（待我处理/对话/任务管理/我的与设备）、ask_user_question 非阻塞问答唤醒、临时租约与自动审批晋升闭环、与 Web 齐平的任务调度管理、类 Windows Hello 扫码绑定、双层推送架构及完整 REST/WS 契约。"
categories: [docs, features]
tags: [flutter, mobile-app, ask-user-question, approval-lease, auto-approval, task-management, qr-auth, codex-handoff]
related_docs:
  - Docs/12_features/2026-12-26-全渠道焦点感知-移动端Web与轻App扫码认证架构设计.md
  - Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md
  - Docs/12_features/2026-12-26-统一模型目录-自定义模型池与任务子任务层级折叠架构设计.md
  - Docs/05_providers_and_models/统一模型目录与模型池接口.md
related_files:
  - Source/PuddingPlatform.Api/Controllers/Api/TaskController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/TaskStageController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/TaskSchedulingController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ApprovalController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ToolApprovalAdminApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/WorkspaceNotificationsController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ConversationOpenApiController.cs
  - Source/PuddingPlatformAdmin/src/services/platform/api.ts
slug: features-pudding-mobile-flutter-app-design-and-codex-handoff-2026-12-26
draft: false
---

# PuddingMobile（Flutter 轻 App）产品设计、接口契约与外部 Codex 开发交付规范

> **文档用途**：本规范是 **PuddingMobile 跨平台轻 App（Flutter）** 的权威设计与工程交付契约，可直接交付给 **外部 Windows Codex 客户端** 独立施工。
> **总架构上位文档**：[全渠道焦点感知、移动端 Web 与轻 App 架构设计](2026-12-26-全渠道焦点感知-移动端Web与轻App扫码认证架构设计.md)。
> **默认服务端地址**：`https://pudding.morenote.top`（支持多服务器配置与开发/内网测试服切换）。
> **代码落点**：本仓库独立子目录 `Source/PuddingMobileApp/`（与后端契约同仓、构建隔离）。

---

## 一、已锁定的 8 项核心架构与产品决策

以下决策已通过多轮需求评审全部锁定，施工方必须严格遵守，不得擅自更改方向：

| # | 维度 | 已锁定方案 |
|---|---|---|
| 1 | **工程位置与一期目标** | 落在 `Source/PuddingMobileApp/`；一期在 Windows 环境验收 **Android APK**（`flutter analyze` / `flutter test` / `flutter build apk`），同时严守平台无关抽象，确保未来可在 macOS 上零重构直出 **iOS / macOS** 构建。 |
| 2 | **双轨并行分工** | **契约先行、客户端与服务端解耦并行**：本仓内部智能体负责 C# 服务端改造（`ask_user_question` 核心工具与唤醒、设备绑定/令牌、临时租约与规则晋升、焦点心跳）；外部 Windows Codex 客户端负责 **纯 Flutter 工程**，严格对齐本文档第 5 节契约并内置 **完整本地 Mock 模式**，不等待服务端全量上线即可独立验收。 |
| 3 | **推送与锁屏到达** | **零门槛双层兜底**：一期采用 **WebSocket 实时长连接 + 本地系统通知（`flutter_local_notifications`）+ Android 可选轻量前台保活通知开关**；服务端在 App 心跳断连超过 `30s` 时自动降级推送 **飞书/备选通道**。代码层抽象 `PushTransportAdapter`，二期平滑接入 FCM / APNs / 国内厂商推送。 |
| 4 | **反打扰与自动审批闭环** | 审批支持 **允许 / 允许（15分钟·1小时·本任务内）/ 拒绝** 且均可附加意见；每次审批卡片提供可选开关 **「建议加入自动审批规则」**；服务端统计近 24h 同类连续人工批准 ≥ 3 次时推送「高频打扰优化建议」供一键固化，持续降低打扰频次。 |
| 5 | **任务管理能力边界** | **业务调度与管理能力与 Web 100% 齐平**（工作区切换、任务/子任务折叠树、新建/编辑、优先级/状态流转/启停/打回/重试/删除、依赖增删、指派智能体、选用调度策略模板与模型池、阶段时间线与 Checklist、批量操作）；PC 端重型手势拖拽 DAG 画布转为移动端原生 **「波次/依赖层级列表 + 依赖选择器」**，复杂模型池 JSON 表单留在 PC Web。 |
| 6 | **工作区智能体对话** | 与 Web 发送消息完全等价（在线/忙碌状态、历史分页、流式 Markdown/代码块/折叠工具卡、发图与文件、停止与排队提示、流内同步渲染 `ask_user_question` 与审批卡）；支持自定义快捷短语、复用手机系统键盘语音输入；顶栏内置 **4 档提醒级别切换（默认 `禁止提示音提醒`）**。 |
| 7 | **认证安全与多服务器** | 默认预填 `https://pudding.morenote.top`，支持保存/切换多服务器；支持 **类 Windows Hello 国密 SM2 扫码配对**（本地生成 `sm2p256v1` 私钥锁入 Android Keystore / iOS Keychain 安全区 + 短期 AccessToken + 可远程吊销单次轮换 RefreshToken）+ 手动输入服务器/配对码兜底；**「扫一扫」同步支持扫码登录 Web/Desktop（SM2 SSO）**；**分级生物识别**：仅高危审批、扫码登录确认（或开启应用锁）要求指纹/面容解锁私钥，提问与聊天免生物识别直达。详见[服务端与 SM2 契约专册](2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)。 |
| 8 | **技术栈与弱网规则** | 锁定主流稳健 Flutter 栈（见第 2 节）；使用轻量本地缓存（`hive_ce`）缓存工作区/待处理队列/任务树/近期消息实现秒开；断网保留表单/消息草稿提示一键重试，**严禁在恢复联网后对审批动作执行静默离线重放**（防误放行）。 |

### 1.1 功能取舍清单（In-Scope vs Phase 2 vs Out-of-Scope）

| 分类 | 内容 |
|---|---|
| **一期必交付（MVP In-Scope）** | 1. 扫码绑定 + 手动服务器/配对码登录 + 多服切换 + 设备密钥签名 + Token 无感刷新<br/>2. Tab 1「待我处理」：`ask_user_question` 问答卡（图/单多选推荐/其他意见）+ 拦截审批卡（允许/临时租约/拒绝+附言+晋升规则建议）+ 阶段确认与验收签收 + 高频打扰规则建议栏<br/>3. Tab 2「对话」：工作区智能体列表、流式对话、图片/附件、内嵌问答/审批同步、快捷短语、4 档提醒级别开关（默认静音）<br/>4. Tab 3「任务管理」：任务/子任务折叠树、全套调度/状态/依赖/模板/模型池选用/阶段时间线/批量操作<br/>5. Tab 4「我的与设备」：多服、提醒与保活配置、锁屏脱敏、生物识别锁、测试通知、Mock 模式开关、设备解绑<br/>6. WebSocket 实时通道 + 本地系统通知 + 深链直达具体卡片 + Android 可选前台保活服务 |
| **二期演进（预留接口/入口）** | 1. `PushTransportAdapter` 接入 APNs / FCM / 国内厂商推送<br/>2. 「扫一扫」支持扫描 Web/Desktop 登录二维码完成单点认证（QR SSO）<br/>3. 接入服务端语音接口（`/api/voice/asr/*`、`/api/voice/tts/*`）实现原生按住说话与语音播报<br/>4. iOS IPA 与 macOS 原生构建打包 |
| **明确不做（Out-of-Scope on Mobile）** | 1. 在线代码编辑器 / Git 冲突逐行三方合并<br/>2. 手势缩放拖拽式 DAG 节点连线画布<br/>3. 复杂模型池 JSON 参数与 CLI 路径底层运维配置<br/>4. 托管运行本地核心或替代 PuddingDesktop 守护进程 |

---

## 二、Flutter 工程结构与技术架构（`Source/PuddingMobileApp/`）

### 2.1 SDK 与核心依赖锁定

- **Flutter SDK**：`>= 3.24.0`（Dart `>= 3.5.0 < 4.0.0`），启用 `strict-casts`、`strict-raw-types` 与 `flutter_lints`。
- **关键依赖清单（`pubspec.yaml`）**：

| 职责 | 推荐包 | 用途与约束 |
|---|---|---|
| 状态管理与 DI | `flutter_riverpod` + `riverpod_annotation` | 全局会话、多服配置、待办聚合、任务树与实时连接状态 |
| 路由与深链 | `go_router` | 4 Tab `StatefulShellRoute` + 通知点击深链（`/inbox/question/:id`、`/inbox/approval/:id`、`/tasks/:id`、`/chat/:agentId`） |
| 网络与拦截器 | `dio` | 统一 BaseURL 切换、Bearer + `X-Device-Id` + `X-Device-Signature` 注入、401 单飞刷新 Token 队列、统一错误映射 |
| 实时流 | `web_socket_channel` + `dio` SSE 读取器 | 支持统一移动端 WS 通道（`/ws/mobile/attention`）与现网 SSE 降级通道（`/api/workspaces/{ws}/notifications/stream`） |
| 加密与安全存储 | `flutter_secure_storage` + `cryptography` | 生成并保管 Ed25519 密钥对、AccessToken、RefreshToken（Android 使用 EncryptedSharedPreferences/Keystore，iOS/macOS 使用 Keychain） |
| 本地缓存 | `hive_ce` + `hive_ce_flutter` | 缓存工作区、最近待办、任务树、近期聊天消息、草稿与用户偏好 |
| 扫码 | `mobile_scanner` | 解析 `pudding_device_enroll`（绑定）与 `pudding_web_login`（二期 SSO）二维码 |
| 生物识别 | `local_auth` | 高危审批二次确认与可选应用锁 |
| 本地通知与保活 | `flutter_local_notifications` + `flutter_foreground_task`（Android 可选） | 实时到达强提醒、通知折叠、点击深链唤醒；Android 后台保活开关默认关闭或由用户按需开启 |
| 渲染与多媒体 | `flutter_markdown` + `photo_view` + `image_picker` + `file_picker` | 对话 Markdown/代码渲染、提问附图双指缩放查看、发图/发文件 |
| 模型序列化 | `freezed` + `json_serializable`（或手写不可变 DTO） | 强类型 camelCase JSON 编解码与 `copyWith` |

### 2.2 目录分层规范（Feature-First + Clean Repository）

```text
Source/PuddingMobileApp/
├── pubspec.yaml
├── analysis_options.yaml
├── README.md                              # Windows 构建、Mock 模式切换与验收说明
├── android/                               # Android 最小权限配置（相机/通知/生物识别/可选前台服务）
├── ios/                                   # 标准模板保留，不写死 Android-only 逻辑到业务层
├── lib/
│   ├── main.dart
│   ├── app/
│   │   ├── app.dart                       # MaterialApp.router + 主题（浅/深色）+ 生命周期监听
│   │   ├── router.dart                    # GoRouter 配置与通知深链解析
│   │   └── theme.dart                     # 紧凑高信息密度暗/亮双色主题、语义风险色标
│   ├── core/
│   │   ├── config/                        # ServerProfile（默认 https://pudding.morenote.top）、DataSourceMode(live|mock)
│   │   ├── auth/                          # Ed25519KeyManager, TokenStore, DeviceSigner, BiometricGuard
│   │   ├── network/                       # ApiClient(Dio), AuthRefreshInterceptor, SseClient, ReconnectingWsClient
│   │   ├── storage/                       # CacheStore(Hive), DraftStore
│   │   ├── notifications/                 # LocalNotificationService, PushTransportAdapter, AttentionPreferenceStore, PresenceReporter
│   │   └── mock/                          # FullMockBackendRepository（全 4 模块内置可交互仿真数据，支持独立验收）
│   └── features/
│       ├── onboarding/                    # 扫码绑定页、确认码核对页、手动服务器/配对码接入页、账号密码兜底登录页
│       ├── inbox/                         # Tab 1: 待我处理列表、AskUserQuestionCard、ApprovalDecisionCard、AutoRuleSuggestionBanner、StageConfirmCard
│       ├── chat/                          # Tab 2: 工作区智能体列表、ChatRoomPage、流式消息渲染、内嵌问答/审批卡、提醒级别弹窗、快捷短语栏
│       ├── tasks/                         # Tab 3: 任务/子任务折叠树、TaskDetailSheet/Page、创建/编辑任务与子任务、依赖波次选择器、策略模板与模型池选用、批量操作栏
│       └── settings/                      # Tab 4: 多服务器管理、提醒与保活策略、自动审批打扰统计、生物识别锁、设备管理与解绑、Mock 开关
└── test/
    ├── unit/                              # Ed25519 签名、Token 刷新并发队列、审批防重放守卫、任务树折叠算法、提问答案组装测试
    ├── contract/                          # REST/WS JSON DTO 序列化与反序列化契约测试（覆盖全部第 5 节接口）
    └── widget/                            # 4 大核心 Tab、ask_user_question 答题与「其他」意见、高危审批防误触、任务折叠与调度抽屉 Widget 测试
```

### 2.3 双数据源模式（`live` / `mock`）与弱网硬性不变量

1. **内置可交互 Mock 模式**：
   - 在登录页右上角与「我的 → 开发者与连接」提供 **`本地仿真模式（Mock）`** 切换（默认 `live`，无后端联调或跑自动化验收时可一键切 `mock`）。
   - `mock` 模式必须在内存中完整模拟：
     - 至少 2 个工作区（`default`、`mobile-lab`）、3 个智能体（API + CLI，含空闲与忙碌状态）；
     - 2 张 `ask_user_question` 卡片（含附图、单选推荐项、多选推荐项、简答题与「其他」自定义意见，提交后在「对话」页立即能看到回投的用户消息与模拟智能体新回合回复）；
     - 3 张审批卡片（1 张普通工具审批、1 张高危删库/发布审批需滑动+生物识别、1 张阶段 `waiting_human` 确认），外加 1 条「高频打扰自动放行建议」；
     - 含 2 级父子折叠关系的任务树（含依赖前置、模型池标签、阶段时间线、Checklist），支持真实增删改、启停、折叠、打回和批量操作。
2. **弱网与缓存硬性不变量**：
   - **秒开读缓存**：工作区列表、待办队列、任务树和最近 50 条对话落入 `hive_ce`，冷启动先渲缓存再静默刷新。
   - **草稿防丢**：聊天输入、提问答案、新建任务表单自动暂存草稿，发送失败保留原内容并展示「重试」。
   - **审批严禁静默离线重放**：用户点击「允许 / 允许 XX 分钟 / 拒绝」若遇到断网或超时，**只能明确报错「网络未连接，审批未提交，请确认上下文后重新点击」**，绝不得写入后台离线队列在联网后偷偷补发。

---

## 三、4 大核心界面与交互设计规范

### 3.1 全局导航壳与顶栏规范

```text
┌────────────────────────────────────────────────────────┐
│ [工作区: default ▾]   [● 已连 · 手机接管]    [🔔 静音] │  ← 顶栏高度 52dp
├────────────────────────────────────────────────────────┤
│                                                        │
│                    当前 Tab 主内容区                    │
│                                                        │
├──────────────┬──────────────┬──────────────┬───────────┤
│  待我处理(3)  │     对话     │   任务管理    │   我的    │  ← 底部 4 Tab
└──────────────┴──────────────┴──────────────┴───────────┘
```

- **默认落点**：冷启动若存在未处理 P0 项（提问 / 审批 / 阶段卡点）自动落到 **Tab 1「待我处理」**；若通过系统通知点击进入，则经 `GoRouter` 深链直接打开对应卡片详情。
- **顶栏 🔔 提醒胶囊**：实时显示当前 4 档提醒级别（默认 `静音` = `禁止提示音提醒`），点击弹出快速切换菜单（4 档切换 +「静音 1 小时」+「打开免打扰设置」），与 Web 端 `attention-preferences` 双向同步。

---

### 3.2 Tab 1：待我处理（Inbox）

按紧迫度分组并支持按工作区/类型过滤：`高危审批` > `智能体提问（ask_user_question）` > `常规拦截审批` > `任务阶段/验收确认` > `异常受阻`。

#### A. 智能体提问单卡片（`ask_user_question`）
- **卡片头部**：来源智能体头像 + 名称 + 接入类型徽标（`CLI` / `API`）+ 工作区名 + 等待时长（如 `2 分钟前`）。
- **正文区**：
  - 醒目标题 `title` + Markdown 描述 `description`；
  - 可选图片横滑画廊 `images[]`：展示缩略图与 `caption`，点击全屏双指缩放查看（`photo_view`）；
  - 问题列表 `questions[]`：
    - `single_select`：单选列表，带 `recommended: true` 的选项置顶并显示绿色「推荐」角标；**强制附加最后一项「其他（输入我的意见）」**，选中后展开多行文本框；
    - `multi_select`：复选框列表，支持「推荐」角标 + **强制附加「其他（补充我的意见）」**；
    - `free_text`：多行文本框（标注必填/选填与 `placeholder`）。
- **整单兜底拒绝/覆写区**：底部提供折叠入口 **「对以上选项均不满意？直接输入我的总体意见」**，输入后允许绕过单题必选直接作为用户的自定义回复提交给智能体。
- **提交后行为**：
  - 按钮变为「正在回投并唤醒 `<智能体名>`…」；
  - 服务端返回 `deliveryState: "woken" | "queued"` 后：
    - 若 `woken`：Toast 提示 *「已回复并唤醒 `<智能体名>` 开启新回合」*，并提供「去对话查看」快捷按钮；
    - 若 `queued`：Toast 提示 *「`<智能体名>` 正在忙碌，回复已按序排队，当前轮结束后自动处理」*；
  - 卡片立即标记已处理并从待办移出，同步撤回本机对应本地通知。

#### B. 拦截审批卡片（Approval + 临时租约 + 反打扰晋升）
- **风险分级头部**：
  - `high`（高危：删除数据、强制推送、生产部署、外发敏感数据等）：红色警示条 +「需滑动/生物识别确认」标识；
  - `medium` / `low`（常规拦截）：琥珀色标识。
- **人话摘要 + 可折叠证据**：
  - 首屏 2 行清晰说明：`智能体` + `工具名` + `操作摘要` + `作用目录/范围`；
  - 点击「展开命令与上下文」查看完整命令参数、目标路径与关联任务/会话链接。
- **决策操作区（严格对齐需求）**：
  1. **附加意见输入框**（默认单行可展开，`placeholder: "可选：给智能体的补充说明或拒绝理由"`）；
  2. **可选规则晋升开关**（仅对非高危常规拦截默认显示，默认未勾选）：
     `[ ] 记住偏好：建议把此类操作加入自动审批规则`；
  3. **三个主决策动作**：
     - **`拒绝`**（次按钮，提交 `decision: "reject"` + `comment`）；
     - **`允许（XX 分钟）`**（带下拉/分段时长选择：`15 分钟` / `30 分钟` / `60 分钟` / `当前任务内`，提交 `decision: "approve_lease"`, `leaseMinutes`, `leaseScope`, `comment`, `suggestAutoRule`）；
     - **`允许（本次）`**（主按钮，提交 `decision: "approve_once"`, `comment`, `suggestAutoRule`）；
  4. **高危防误触**：`riskLevel == "high"` 时禁用单击「允许」，改为 **右滑滑块确认**，且当设备支持生物识别并开启「高危审批验证」时调起 `local_auth` 指纹/面容签名验证。
- **顶部高频打扰自检横幅（反打扰闭环）**：
  - 当服务端返回 `approvalHotspots.length > 0`（如近 24h 某类工具/路径已被连续人工放行 ≥ 3 次）时，Inbox 顶部展示浅蓝提示卡：
    *「自动审批可优化：`dotnet test` 在 worktree 中已打扰你 4 次」* → 右侧按钮 **「查看并一键放行」** / **「忽略」**，点开后确认规则范围即可调用 `POST /api/approval-rules/promote` 收编进自动审批白名单。

#### C. 任务阶段人工卡点与验收签收卡
- 展示阶段名称（如 `调研待确认` / `规划待确认` / `成果验收`）、Checklist 通过进度（如 `5/5`）、关键结论与交付分支/提交摘要；
- 动作：`批准进入下一阶段` / `打回重做`（弹出选择回退阶段 `research|plan|implement|verify` + 必填原因）/ `取消任务`。

---

### 3.3 Tab 2：对话（Workspace Agent Chat）

与 Web 端向工作区智能体发消息完全等价：
1. **智能体列表视图（二级入口或顶部抽屉切换）**：
   - 展示当前工作区全部智能体（头像、名称、`API` / `CLI` 标识、实时状态 `空闲 / 忙碌中 / 离线`、未读消息数、最近一条消息摘要）；
   - 点击即进入该智能体主会话（对齐 Web `conversation-open` 逻辑），并支持切换历史会话或新建会话。
2. **对话流渲染**：
   - 向上滚动分页加载历史消息；
   - 实时流式接收增量回复（Markdown 富文本、表格/代码块独立横向滚动 + 一键复制、思考过程与工具调用折叠胶囊）；
   - **内嵌同步卡片**：若当前会话存在进行中的 `ask_user_question` 或审批拦截，直接在对话流底部内嵌渲染可交互卡片，与「待我处理」Tab 共享同一 Riverpod 状态源，任一处提交后另一处毫秒级同步置为已完成；
   - **忙碌排队与中止**：当智能体正在生成或忙碌时，支持点击「停止生成」，也支持继续发送新消息并明确标注 *「已进入智能体消息队列」*。
3. **底部单手输入区**：
   - 多行自适应输入框（直接支持手机系统键盘自带的语音转文字输入）；
   - 附件按钮：相册选图 / 拍照上传（走现网 `/api/workspaces/{ws}/vision-artifacts` 或附件接口）/ 选择文件；
   - 输入框上方可横滑快捷短语条（如「继续推进」「汇报当前卡点」「+ 转为任务」，用户可在设置中增删）；
   - **顶栏提醒级别快速入口**：直接显示当前提醒档位（`禁止提示音提醒（默认）` / `仅需要我的时候提醒` / `智能提醒` / `详细提醒`），确保用户在 Chat 页面触手可及。

---

### 3.4 Tab 3：任务管理（Tasks · 与 Web 齐平）

严格使用 **「任务 / 子任务」** 术语（不出现“母卡 / 子卡”）：

1. **顶部筛选与工具条**：
   - 状态分组筛选（`全部 / 待我确认 / 进行中 / 待开始 / 受阻 / 已完成`）、搜索框、优先级/模块/里程碑/指派人多维筛选抽屉；
   - 一键 **「全部展开 / 全部折叠」** 按钮（默认折叠或记忆上次展开状态）；
   - 顶部或右下角 **`+ 新建任务`** 按钮；长按任意卡片进入 **多选批量操作模式**。
2. **任务 / 子任务折叠树列表**（对接现网 `GET /api/workspaces/{ws}/tasks/hierarchy`）：
   - 顶层任务卡显示：标题、优先级色标（`P0–P3`）、状态徽标、当前阶段徽标（如 `2·规划中`）、绑定模型池名、指派智能体头像、子任务进度条（如 `2/5`）；
   - 点击 `▸ 子任务 2/5` 原地展开该任务下所有子任务（支持多级缩进或两级清晰缩进，每条子任务显示状态、前置依赖阻塞标记、指派人和快捷启停按钮）；
   - 展开区域底部提供 **`+ 添加子任务`** 行内快建入口（自动填充 `parentTaskId`）。
3. **任务详情与完整调度抽屉（与 Web 操作 100% 齐平）**：
   - **概览与编辑**：标题、Markdown 描述、验收标准、优先级、任务类型、模块/里程碑/标签、归属父任务调整（`PUT /tasks/{id}/parent`）；
   - **调度编排**：
     - 切换 **调度策略模板**（读取现网 `dispatch-policy-templates` 并调用 `apply-template`）；
     - 浏览与选择 **模型池**（读取现网 `GET /api/workspaces/{ws}/model-pools`，展示池名称、成员数与 `allowCodeWrite` 标记）；
     - 指派 / 更换智能体（`POST /tasks/{id}/assign`）、开启/关闭自动推进开关；
   - **依赖波次视图（替代桌面拖拽 DAG）**：
     - 清晰列出「前置依赖（未完成标红阻塞）」与「后续被阻塞任务」；
     - 支持搜索并添加/移除前置依赖（对接 `task-scheduling/dependencies`）；
   - **阶段时间线与 Checklist**：
     - 查看 `research → plan → implement → verify → approve` 阶段状态、执行日志摘要与 Checklist 逐项勾选（`stages/{stageId}/checklist`）；
     - 执行阶段动作：派发（`dispatch`）、人工批准/打回（`decide` / `rollback` 选目标阶段+填原因）；
   - **生命周期快捷操作栏**：`立即运行 (run-now)`、`停止执行 (stop-execution)`、`恢复 (resume)`、`重排 (requeue)`、`关闭 (close)`、`取消 (cancel)`、`归档 (archive)`、`删除`；
   - **留言与交付动态**：查看任务评论/交付物记录并发表新评论。
4. **批量操作底栏（多选模式）**：
   - 支持批量修改优先级/状态（`POST /tasks/batch`）、批量套用调度策略模板（`POST /tasks/batch-dispatch-policy`）。

---

### 3.5 Tab 4：我的与设备（Me & Devices）

1. **当前连接与多服务器管理**：
   - 显示当前服务端地址（默认 `https://pudding.morenote.top`）、登录用户、WebSocket 在线绿点、最后心跳时间；
   - 点击「切换 / 添加服务器」可管理多套服务端环境（如生产服、内网测试服、本机局域网调试服），每套独立隔离 Token 与缓存命名空间。
2. **扫一扫与设备绑定**：
   - **「扫一扫」主入口**：自动根据二维码 `kind` 路由：
     - `pudding_device_enroll` → 执行新服务器绑定与 6 位核对码确认；
     - `pudding_web_login` → 二期预留（一期给出清晰提示「扫码单点登录将在服务端 SSO 上线后自动启用」并保留确认页框架）；
   - **手动接入兜底**：输入服务器 URL + 配对码（或开发态账号密码登录 `POST /api/login/account`）。
3. **提醒、保活与反打扰配置**：
   - 4 档提醒级别（默认 `禁止提示音提醒`）；
   - 桌面超时升级等待时长（`30s / 60s / 180s / 立即同步`）；
   - 免打扰时段（如 `22:30 - 08:00`）、锁屏通知隐私脱敏（默认开启）；
   - Android 后台轻保活通知开关（说明电量影响与厂商白名单引导）；
   - **「发送测试提醒」** 按钮（本地立即触发一条测试通知，验证声音、震动与深链跳转）。
4. **自动审批健康度与规则建议**：
   - 对接 `GET /api/tool-approval/stats` 与 `GET /api/me/approval-hotspots`，展示近 7 天「自动放行率」「人工打扰次数」「高频待优化规则列表」，支持查看与一键收编。
5. **安全与调试**：
   - 「高危审批需要指纹/面容确认」（默认开启，设备不支持生物识别时自动降级为右滑确认）；
   - 「开启应用锁」（默认关闭）；
   - 当前设备名称、Ed25519 公钥短指纹、**「解绑并退出当前设备」**；
   - 数据源模式开关（`Live 真实服务端` / `Mock 本地仿真`）。

---

## 四、实时连接、本地通知与焦点感知协议

### 4.1 双层推送与自动兜底机制

```mermaid
flowchart LR
    S["PuddingStudio 服务端"] -->|主通道: WS/SSE 毫秒级直推| A["Flutter App (前台或后台保活)"]
    A --> N["flutter_local_notifications<br/>本地系统通知 + 折叠 + 深链"]
    S -->|兜底: App 心跳离线 > 30s| F["飞书 / Webhook 通道兜底"]
    S -.->|二期插拔: PushTransportAdapter| P["FCM / APNs / 国内厂商推送"]
```

- **心跳与焦点上报**：
  - App 处于前台时，每 `15s`（或在切换 Tab / 工作区 / 会话 / 前后台时立即）上报 `POST /api/me/presence/heartbeat`：
    `{ deviceId, clientKind: "mobile_app", focusState: "focused" | "background", activeWorkspaceId, activeSessionId, activeTaskId }`。
  - 若服务端检测到 App WS 断连且超过 `30s` 无心跳，P0 提问/审批事件自动升级至用户配置的飞书/备选通道，保证绝不卡死任务。
- **跨端消音撤回**：
  - 收到 `attention.resolved` 事件后，App 立即调用 `flutter_local_notifications.cancel(notificationId)` 撤回通知栏中已失效卡片，并同步更新待办角标。
- **通知折叠与锁屏隐私**：
  - 同一工作区使用固定分组键 `pudding-attn-<workspaceId>`；
  - 开启锁屏隐私脱敏时，系统通知正文仅显示 *「PuddingStudio · 有 N 项待处理（工作区 `<name>`）」*，点击解锁进 App 后才展示完整题干或命令。
  - **禁止在通知栏直接对高危审批提供裸点「允许」动作**。

---

## 五、完整服务端接口与实时事件契约

> **双轨并行说明**：下表明确区分 **「现网已有接口（直接复用）」** 与 **「服务端待新增/扩展接口（契约冻结，App 按此实现并通过 Mock 模式自测）」**。所有接口均使用 `camelCase` JSON，时间统一 ISO 8601 UTC 字符串。

### 5.1 认证与设备绑定

| 状态 | 方法与路由 | 说明与契约 |
|---|---|---|
| 现网已有 | `POST /api/login/account` | 兜底/开发调试登录（`username`, `password`），`GET /api/currentUser` 获取当前用户 |
| **服务端新增** | `POST /api/mobile/enrollments` | 桌面 Web 发起，返回二维码载荷 `{ v: 1, kind: "pudding_device_enroll", server, enrollmentId, challenge, keyAlgorithm: "sm2", expiresAtUtc }`（120s 有效） |
| **服务端新增** | `POST /api/mobile/enrollments/{id}/claim` | App 扫码后提交 `{ deviceName, platform: "android"|"ios"|"macos", keyAlgorithm: "sm2", devicePublicKeyBase64, signatureBase64, appVersion }`（对 `enrollmentId + ":" + challenge` 用国密 SM2 私钥签名，默认 ID `1234567812345678`）；返回 `{ verificationCode: "482910", pollToken, keyFingerprint, expiresAtUtc }` |
| **服务端新增** | `GET /api/mobile/enrollments/{id}/status?pollToken=...` | App 轮询（2s 间隔）直到 `status == "approved"`，返回 `{ status, deviceId, keyAlgorithm: "sm2", accessToken, accessTokenExpiresAtUtc, refreshToken, user }` |
| **服务端新增** | `POST /api/mobile/enrollments/{id}/approve` | 桌面 Web 核对 6 位码后确认授权 |
| **服务端新增** | `POST /api/mobile/auth/refresh` | 请求 `{ deviceId, refreshToken, timestampUtc, signatureBase64 }`（SM2 签名 `deviceId + ":" + timestampUtc`），返回新 `accessToken` 与轮换后的 `refreshToken` |
| **服务端新增** | `GET /api/me/devices`<br/>`DELETE /api/me/devices/{deviceId}` | 查询/解绑吊销设备 |
| **服务端新增（SM2 SSO）** | `POST /api/auth/qr-login`<br/>`POST /api/auth/qr-login/{loginId}/confirm` | App 扫码登录 `https://pudding.morenote.top`（SM2 签名 `qr_login:${loginId}:${challenge}:${deviceId}:${timestampUtc}`） |

### 5.2 智能体提问单（`ask_user_question` 非阻塞唤醒闭环）

| 状态 | 方法与路由 | 说明与契约 |
|---|---|---|
| **服务端新增** | `GET /api/me/questions?status=pending&workspaceId=...` | 拉取当前用户跨工作区待回答问题单列表 |
| **服务端新增** | `GET /api/me/questions/{questionId}` | 获取单张问题单完整详情 |
| **服务端新增** | `POST /api/me/questions/{questionId}/answer` | 提交用户作答（幂等键 `idempotencyKey`），服务端自动路由至原 API/CLI 智能体触发新回合唤醒（忙时入队） |

**`AgentQuestionDto` 结构**：
```json
{
  "questionId": "qst_01J...",
  "workspaceId": "default",
  "agentId": "default.global_general-assistant.xxx",
  "agentName": "架构助手",
  "agentSourceKind": "cli",
  "sessionId": "sess_xxx",
  "taskId": "task_xxx",
  "title": "确认模型池写入策略",
  "description": "请确认是否允许 API 模型池参与编码阶段。",
  "images": [
    { "url": "/api/files/att_01", "caption": "当前配置截图" }
  ],
  "questions": [
    {
      "id": "q1",
      "kind": "single_select",
      "prompt": "API 模型是否允许参与编码阶段？",
      "required": true,
      "allowOther": true,
      "options": [
        { "id": "opt_both", "label": "两者都支持，由策略决定", "recommended": true },
        { "id": "opt_readonly", "label": "仅允许调研/规划/验收", "recommended": false }
      ]
    },
    {
      "id": "q2",
      "kind": "multi_select",
      "prompt": "希望开启哪些提醒渠道？",
      "required": false,
      "allowOther": true,
      "options": [
        { "id": "app", "label": "手机 App", "recommended": true },
        { "id": "feishu", "label": "飞书", "recommended": false }
      ]
    },
    {
      "id": "q3",
      "kind": "free_text",
      "prompt": "其他补充说明",
      "required": false,
      "placeholder": "可留空"
    }
  ],
  "status": "pending",
  "createdAtUtc": "2026-12-26T09:30:00Z"
}
```

**`POST /api/me/questions/{questionId}/answer` 请求与响应**：
```json
// Request
{
  "idempotencyKey": "uuid-v4",
  "answers": [
    { "questionId": "q1", "selectedOptionIds": ["opt_both"], "otherText": null },
    { "questionId": "q2", "selectedOptionIds": ["app"], "otherText": "周末勿扰" },
    { "questionId": "q3", "freeText": "优先保障稳定性" }
  ],
  "overrideFeedback": null
}

// Response (200 OK)
{
  "questionId": "qst_01J...",
  "status": "answered",
  "deliveryState": "woken",
  "targetSessionId": "sess_xxx",
  "deliveredMessageId": "msg_xxx"
}
```
> 并发冲突处理：若问题已被桌面端抢先回答，返回 `409 Conflict` `{ "code": "already_resolved", "resolvedByClient": "web", "resolvedAtUtc": "..." }`，App 温和提示并移出待办，不弹报错红框。

### 5.3 审批、临时租约与自动审批晋升

| 状态 | 方法与路由 | 说明与契约 |
|---|---|---|
| 现网已有（**扩展字段**） | `POST /api/sessions/{sessionId}/decide` | 现网接收 `{ approvalId, decision, reason }`；**扩展兼容字段**：`decision` 支持 `"approve" | "approve_lease" | "reject"`，新增可选 `leaseMinutes`（`15|30|60`）、`leaseScope`（`"agent_workspace_tool" | "current_task"`）、`comment`、`suggestAutoRule`（bool）、`idempotencyKey`、`deviceSignature`（高危审批） |
| 现网已有 | `GET /api/tool-approval/allowlist`<br/>`GET /api/tool-approval/stats` | 查询当前自动放行白名单与审批统计 |
| **服务端新增** | `GET /api/me/attention-inbox?workspaceId=...` | 跨工作区统一聚合 `questions[]` + `approvals[]` + `taskConfirmations[]` + `blockedAlerts[]` + `approvalHotspots[]` |
| **服务端新增** | `GET /api/me/approval-hotspots`<br/>`POST /api/approval-rules/promote` | 获取近期高频人工打扰热点（连续批准 ≥ 3 次）并一键晋升为自动审批白名单规则 |

### 5.4 工作区智能体对话（复用现网真实端点）

| 状态 | 方法与路由 | 说明 |
|---|---|---|
| 现网已有 | `GET /api/workspaces` | 工作区列表 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/agents`<br/>`GET /api/workspaces/{workspaceId}/agents/status` | 工作区智能体列表与在线/忙碌实时状态 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/agents/{agentId}/conversation-open` | 打开/定位该智能体主会话 |
| 现网已有 | `GET /api/conversations/{conversationId}/history`<br/>`GET /api/sessions/{sessionId}/messages` | 分页拉取对话历史 |
| 现网已有 | `POST /api/v1/conversations/{conversationId}/turns`（Header `X-Workspace-Id`） | 发送用户消息（与 Web 完全一致；忙时走服务端排队） |
| 现网已有 | `GET /api/sessions/{sessionId}/events?from={cursor}&limit=100` | 增量事件回放与游标续传 |
| 现网已有 | `POST /api/workspaces/{workspaceId}/vision-artifacts` | 上传图片附件 |

### 5.5 任务管理（全量复用现网真实端点）

| 状态 | 方法与路由 | 说明 |
|---|---|---|
| 现网已有 | `GET /api/workspaces/{workspaceId}/tasks/hierarchy` | 获取任务 / 子任务折叠层级树 |
| 现网已有 | `GET / POST /api/workspaces/{workspaceId}/tasks`<br/>`GET / PATCH / DELETE /api/workspaces/{workspaceId}/tasks/{taskId}` | 任务与子任务 CRUD |
| 现网已有 | `PUT /api/workspaces/{workspaceId}/tasks/{taskId}/parent` | 调整任务归属父级 |
| 现网已有 | `GET / POST /api/workspaces/{workspaceId}/tasks/{taskId}/comments` | 任务留言与交付物记录 |
| 现网已有 | `POST /api/workspaces/{workspaceId}/tasks/{taskId}/{assign\|run-now\|stop-execution\|close\|cancel\|reopen\|archive\|mark-failed\|resume\|requeue}` | 全部调度与生命周期指令 |
| 现网已有 | `POST /api/workspaces/{workspaceId}/tasks/batch`<br/>`POST /api/workspaces/{workspaceId}/tasks/batch-dispatch-policy` | 批量属性更新与批量套用调度模板 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/tasks/inbox`<br/>`POST /api/workspaces/{workspaceId}/tasks/{taskId}/confirm/{runId}/{nodeId}` | 流水线/任务待确认项拉取与批准 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/tasks/{taskId}/room`<br/>`POST /api/workspaces/{workspaceId}/tasks/{taskId}/stages/apply-template`<br/>`POST /api/workspaces/{workspaceId}/tasks/{taskId}/stages/{stageId}/{dispatch\|checklist\|deliver\|decide\|rollback}` | 阶段时间线、策略模板应用、Checklist、阶段决策与打回 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/dispatch-policy-templates`<br/>`GET /api/workspaces/{workspaceId}/model-pools` | 获取可选调度策略模板与有效模型池列表 |
| 现网已有 | `GET /api/workspaces/{workspaceId}/task-scheduling/tasks/{taskId}/dependencies`<br/>`POST / DELETE /api/workspaces/{workspaceId}/task-scheduling/dependencies` | 查询、新增与拆除任务前置依赖 |

### 5.6 提醒偏好、焦点心跳与实时推送通道

| 状态 | 方法与路由 | 说明 |
|---|---|---|
| **服务端新增** | `GET / PUT /api/me/attention-preferences` | 同步 `level: "muted"|"attention_only"|"smart"|"verbose"`（默认 `"muted"`）、`desktopEscalationSeconds`（默认 `60`）、`quietHours`、`lockScreenRedact`（默认 `true`）、`channels` |
| **服务端新增** | `POST /api/me/presence/heartbeat` | 上报移动端焦点状态与活跃工作区/会话/任务 |
| **服务端新增**（降级复用现网 SSE） | `WSS /ws/mobile/attention`（降级：`GET /api/workspaces/{workspaceId}/notifications/stream`） | 实时下发事件信封：`{ eventId, eventType, workspaceId, occurredAtUtc, payload }` |

**统一实时事件类型（`eventType`）**：
- `question.created` / `question.answered`
- `approval.requested` / `approval.resolved`
- `task.confirmation_requested` / `task.updated`
- `attention.resolved`（跨端消音与本地通知撤回）
- `chat.turn_delta` / `chat.turn_completed` / `chat.agent_status_changed`
- `approval.hotspot_detected`（高频打扰规则优化提醒）

---

## 六、外部 Windows Codex 客户端分里程碑施工与验收标准

### 6.1 推荐施工顺序（供外部 Windows Codex 按阶段提交）

1. **Milestone F1 — 工程脚手架、安全认证与双数据源框架**：
   - 初始化 `Source/PuddingMobileApp/`、主题/路由、多服务器管理（默认 `https://pudding.morenote.top`）；
   - 实现 Ed25519 密钥管理、`flutter_secure_storage`、扫码配对页（+ 手动配对/密码兜底）、Dio 令牌无感刷新拦截器、`DataSourceMode(live|mock)` 与全套 `FullMockBackendRepository`；
   - 补齐密钥签名与 DTO 契约单测。
2. **Milestone F2 — Tab 1「待我处理」与实时通知/焦点闭环**：
   - 实现 `ask_user_question` 完整答题卡（附图缩放、单/多选推荐标、强制「其他」与整单意见、唤醒/排队反馈）；
   - 实现审批卡（允许 / 允许 15m·30m·60m·本任务 / 拒绝 + 附言 + 规则晋升开关 + 高危右滑与 `local_auth` 指纹确认 + 严禁离线重放守卫 + 高频打扰优化横幅）；
   - 接入 `ReconnectingWsClient`（含 SSE 降级）、`flutter_local_notifications`（含折叠、锁屏脱敏、深链直达、`attention.resolved` 自动撤回）、Android 可选前台保活开关与心跳上报。
3. **Milestone F3 — Tab 2「对话」与 4 档提醒控制**：
   - 实现工作区智能体列表与在线/忙碌状态、主会话打开与历史分页、流式 Markdown/代码块/折叠工具卡、图片与文件发送、排队与中止、内嵌同步渲染 `ask_user_question` 与审批卡、快捷短语栏；
   - 实现顶栏 4 档提醒级别切换（默认 `禁止提示音提醒`）与设置持久化同步。
4. **Milestone F4 — Tab 3「任务管理」（与 Web 齐平）**：
   - 实现父子任务折叠树（`tasks/hierarchy`）、多维筛选与全展/全折、新建/编辑任务与行内快建子任务；
   - 实现完整调度详情页：策略模板与模型池选用、指派智能体、波次依赖列表与增删、阶段时间线/Checklist/批准/打回、全部生命周期指令与多选批量操作。
5. **Milestone F5 — Tab 4「我的与设备」、测试补齐与 Android APK 交付**：
   - 实现设备指纹与解绑、多服切换、自动审批统计页、测试推送、二期 SSO 扫码入口占位；
   - 跑通全量静态分析、单元/契约/Widget 测试及 Android APK 打包。

### 6.2 外部 Windows Codex 强制验收门禁

交付时必须在 Windows 环境下实际运行并附上完整命令输出：

```powershell
cd Source/PuddingMobileApp
flutter pub get
flutter analyze --fatal-infos
flutter test --reporter expanded
flutter build apk --debug
```

**交付物核对清单**：
- [ ] `flutter analyze --fatal-infos` 0 error / 0 warning；
- [ ] `flutter test` 全部通过（必须包含：Ed25519 签名、审批防离线重放、第 5 节全部 DTO 契约、`ask_user_question` 含「其他」意见、高危审批滑动确认、任务/子任务折叠树与批量调度、4 档提醒默认值 `禁止提示音提醒`）；
- [ ] `flutter build apk --debug` 成功产出可安装的 `build/app/outputs/flutter-apk/app-debug.apk`；
- [ ] 在 `Mock` 模式下启动无需服务端即可完整体验 4 个 Tab 的全部交互；切回 `Live` 模式默认指向 `https://pudding.morenote.top`；
- [ ] 所有改动仅位于 `Source/PuddingMobileApp/`（不污染 `Source/PuddingPlatform` 或 `Source/PuddingPlatformAdmin`），严禁将 `.apk`、`.dart_tool/`、`build/` 提交入库（确保 `.gitignore` 完备）。
