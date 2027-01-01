# PuddingPlatformAdmin / src 代码地图

> 上级索引：[PuddingPlatformAdmin](../code_map.md) · 定位：前端核心源码目录，承载应用挂载、全局样式/请求错误拦截、平台 API 客户端与业务页面。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `pages/` | 全部业务页面（Chat 工作台、任务看板、工作区、LLM 资源池、存储与系统管理） | [pages/code_map.md](pages/code_map.md) |

## 核心源码入口

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [app.tsx](app.tsx) | Umi 运行时入口（布局、初始化状态与 `FrontendVersionBadge` 挂载） | 保持 React 19 补丁加载顺序 |
| [全局搜索](components/GlobalSearch/index.tsx) | 快速查找、命令面板和全局检索 | 通过 `innerProvider` 挂在账号模型内，并排打开由工作台接管 |
| [access.ts](access.ts) | 前端路由与按钮权限定义 | — |
| [工作区角色](contracts/workspaceRole.ts) · [路由分流](utils/workspaceNavigation.ts) · [工作区守卫](components/WorkspaceAccessGuard/index.tsx) | 五种角色与门户、研发台入口 | 仅空角色回退旧等级，未知角色按查看者处理 |
| [问题反馈与复测](components/feedback/) · [制成品与发布](components/artifact-center/) | 门户和任务中心共享反馈、分诊与复测操作，制成品可关联版本提单 | [分诊和复测](services/feedbackApi.ts) · [制成品接口](services/artifactsApi.ts) |
| [共享 Markdown](components/markdown/RichMarkdown.tsx) · [统一编辑器](components/markdown/PuddingMarkdownEditor.tsx) | Chat 和任务复用渲染层 | [图表](components/markdown/MermaidBlock.tsx)和[编辑内核](components/markdown/CodeMirrorMarkdownCore.tsx)按需加载 |
| [任务创作台](components/tasks/TaskEditorWorkspace.tsx) · [建单规则](components/tasks/taskIntent.ts) | Studio 标签和独立工作台共用编辑表单 | [草稿](components/tasks/taskEditorDraft.ts)按工作区及任务或新建草稿编号隔离 |
| [插图队列](components/markdown/useOptimisticImageUpload.ts) · [私有图片](components/tasks/TaskPicture.tsx) | 插图按占位地址回填 | 只为当前工作区的私有图片发起鉴权请求 |
| [任务契约](contracts/tasks.ts) | 任务、执行、依赖、事件与流水线状态类型 | 契约层不依赖服务或界面。服务层通过 [应用入口](app.tsx) 注册的确认函数复核任务资源冲突 |
| [requestErrorConfig.ts](requestErrorConfig.ts) | 统一请求拦截、鉴权头与错误提示配置 | [RecoveryMessage](components/RecoveryMessage.tsx) 按[展示规则](taskPresentation/index.ts)提供下一步操作，技术详情默认折叠 |
| [平台 API 入口](services/platform/api.ts) · [领域实现](services/domains/) | 工作区、会话、智能体、技能、模型、语音、团队、管理、安全和其他服务 | 入口仅重导出。大域按子功能分文件，跨域依赖直连定义，禁止从入口回引 |
| [services/platform/](services/platform/) · [services/modelPoolApi.ts](services/modelPoolApi.ts) · [services/taskStageV2Api.ts](services/taskStageV2Api.ts) | 平台业务 API、统一模型目录/CLI 提供方/模型池 API 与六阶段任务调度 API | Provider DTO 不含协议，Model DTO 必填协议；模型池覆盖与阶段模板绑定统一走 `allowedPoolIds` 与工作区有效池 |
| [页面状态](components/FeedbackStates.tsx) · [主题色与浮层](components/ThemeMode/tokens.ts) · [任务词表](services/platform/taskStatus.ts) | 骨架、空态、故障分开呈现。按钮前景与背景随主题一起切换，嵌套浮层共用遮罩 | [全局样式](global.style.ts) |
| [components/](components/) · [窄屏抽屉与弹窗](components/ResponsiveOverlay.tsx) · [components/model-pools/](components/model-pools/) | 跨页通用 UI 组件（版本徽标、头部、模型池编辑器 `ModelPoolEditorDrawer` 与元数据翻译） | — |
| [QuickSettings](components/QuickSettings/code_map.md) | 快捷设置 | MCP 明文密钥仅在新建或重置当次窗口内存可复制，关闭即清空 |
| [Git 仓库](components/git/GitConsolePanel.tsx) · [分支/远程](components/git/BranchesAndRemotes.tsx) · [工作树](components/git/WorktreesPanel.tsx) | 窄栏五分区（变更/历史/分支/工作树/GitHub），≥680px 主从双栏 | 只有响应提供的物理路径可复制 |
| [Diff 标签页](components/git/GitDiffTabView.tsx) · [Monaco](components/git/MonacoDiff.tsx) · [批注](components/git/LineNotes.tsx) | 按需加载全高对比，支持语法高亮、折叠未变更行和 <760px 自动行内 | 批注随交付轮次写入任务讨论 |
| [交付入口](components/git/GitButton.tsx) · [GitView](components/git/GitView.tsx) | 锁定交付快照 | [Git 接口](components/git/gitApi.ts)与[写操作](components/git/gitWrite.ts)按工作区与根目录校验能力 |
| [GitHub 协作](components/github/GitHubPanel.tsx) · [详情标签页](components/github/GitHubItemTabView.tsx) | `gh` 状态诊断、Issue/PR 筛选与详情、受控创建 Issue/Draft PR/评论、引用到对话草稿与任务双向关联 | [GitHub 接口](components/github/githubApi.ts)按 `ws:github.read/write` 门控，无 `gh` 时优雅降级不影响本地 Git |
| [WorkspacePathPicker](components/WorkspacePathPicker/code_map.md) | 项目基路径选择 | 表单一律经 `WorkspacePathFormItems` 接入，编辑表单必须回填原值（服务端 PUT 为整体覆盖） |
| [任务展示规则](taskPresentation/index.ts) | 确认选项、版本凭据、报告计数与提示文案 | [独立编译边界](../tsconfig.taskPresentation.json)不引用页面或接口 |
| [components/tasks/](components/tasks/) · [筛选与计数](components/tasks/TaskCatalogControls.tsx) · [任务目录](components/tasks/useTaskCatalog.ts) | Studio 和工作区任务页共用任务目录 | 目录按筛选全集计数 |
| [进展](components/tasks/taskProgress.ts) · [个人收件箱](components/tasks/useTaskInbox.ts) · [讨论](components/tasks/TaskThread.tsx) | Studio 和工作区任务页共用的进展、个人请求与讨论 | 个人请求单独按卡计数。运行快照只补充节点文案 |
| [utils/](utils/) · [hooks/](hooks/) · [layouts/](layouts/) | 工具函数、共享 Hooks 与布局 | [视口断点](utils/viewport.ts)供 [模式判断](hooks/useViewportMode.ts) 与样式使用，[可见视口](hooks/useVisualViewport.ts) 在应用根节点同步键盘和高度变量 |
| [locales/](locales/) | 多语言文案目录 | — |
