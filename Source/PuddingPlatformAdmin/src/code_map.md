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
| [access.ts](access.ts) | 前端路由与按钮权限定义 | — |
| [requestErrorConfig.ts](requestErrorConfig.ts) | 统一请求拦截、鉴权头与错误提示配置 | [RecoveryMessage](components/RecoveryMessage.tsx) 按[展示规则](taskPresentation/index.ts)提供下一步操作，技术详情默认折叠 |
| [services/platform/](services/platform/) | 平台业务 API 与实时语音客户端（[api.ts](services/platform/api.ts) · [realtimeAsr.ts](services/platform/realtimeAsr.ts) · [toolPlugins.ts](services/platform/toolPlugins.ts) · [agentAdapters.ts](services/platform/agentAdapters.ts) · [mcpBindingsApi.ts](services/platform/mcpBindingsApi.ts)） | Provider DTO 不含协议，Model DTO 必填协议；本机 MCP 绑定管理直连 `/api/workspaces/{workspaceId}/mcp-bindings` |
| [components/](components/) | 跨页通用 UI 组件（版本徽标、头部、通用控件、[QuickSettings](components/QuickSettings/code_map.md) 可复用客户端风快速设置与本机 MCP 共享面板、[WorkspacePathPicker](components/WorkspacePathPicker/code_map.md) 工作区项目基路径选择器等） | 项目基路径表单一律经 `WorkspacePathFormItems` 接入；编辑表单必须回填原值（服务端 PUT 为整体覆盖）；MCP 明文密钥仅在新建/重置当次窗口内存可复制，关闭即清空 |
| [任务展示规则](taskPresentation/index.ts) | 确认选项、版本凭据、报告计数与提示文案 | [独立编译边界](../tsconfig.taskPresentation.json)不引用页面或接口 |
| [components/tasks/](components/tasks/) | Studio 和工作区任务页共用的[筛选与计数](components/tasks/TaskCatalogControls.tsx)、[任务目录](components/tasks/useTaskCatalog.ts)、[进展](components/tasks/taskProgress.ts)、[个人收件箱](components/tasks/useTaskInbox.ts)与[讨论](components/tasks/TaskThread.tsx) | 目录按筛选全集计数，个人请求单独按卡计数。运行快照只补充节点文案 |
| [utils/](utils/) · [hooks/](hooks/) · [layouts/](layouts/) | 工具函数（含 `frontendBuild.ts`）、共享 Hooks 与布局 | — |
| [locales/](locales/) | 多语言文案目录 | — |
