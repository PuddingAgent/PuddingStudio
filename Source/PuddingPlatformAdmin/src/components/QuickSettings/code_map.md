# QuickSettings 代码地图

> 上级索引：[src/code_map.md](../../code_map.md) · 定位：桌面客户端风可复用快速设置模态与本机 MCP 共享配置面板。

## 核心入口

| 文件 | 用途 | 关键约束 |
|------|------|----------|
| [index.ts](index.ts) | 模块公开导出（模态、面板、纯规则与类型） | — |
| [QuickSettingsModal.tsx](QuickSettingsModal.tsx) | 左侧分类导航 + 右侧卡片容器；持有仅窗口存活的 `sessionTokens` 内存态，支持 Esc 与方向键切栏 | 关闭模态或切换工作区立即清空明文密钥；不写存储/URL/日志 |
| [McpSharePanel.tsx](McpSharePanel.tsx) | 本机 MCP 服务监听状态、端口即时修改与回落告警、外部接入列表（`tablist` 键盘切换）与连接详情缓存 | 修改端口成功或手动刷新时必须清空连接缓存重新拉取端点；请求均带 `AbortController` |
| [McpBindingConfigPanel.tsx](McpBindingConfigPanel.tsx) | `McpBindingEditorPanel`（开关、改名、权限即改即生效、折叠额度、分层重置/吊销/删除）与 `McpBindingCreatePanel` | 供模态与新建/快捷编辑抽屉复用；`App.useApp()` 在无 `<App>` 外壳时回落静态 `message` |
| [McpConnectionOutputCard.tsx](McpConnectionOutputCard.tsx) | 端点状态/加载骨架/失败重试、单次密钥展示、一键复制提示词与 JSON 及剪贴板降级展开预览 | 区分“接口失败”与“服务未监听”，不得将读取错误误报为未监听 |
| [McpPermissionGroupList.tsx](McpPermissionGroupList.tsx) | 6 组权限整行可点勾选清单与二期远端工具包折叠占位 | `hub.identity` 强制锁定必选；默认文案不直出内部工具名 |
| [mcpPayload.ts](mcpPayload.ts) | 端口校验/回落判定、权限归一、`mcpServers` JSON、接入提示词生成与 API 错误文案映射 | 纯函数层，不依赖 React 或网络客户端 |
| [QuickSettingsModal.less](QuickSettingsModal.less) | 亮/暗双主题 CSS 变量样式与窄屏（≤720px）堆叠布局 | 依赖 `--pudding-chat-*` / `--pudding-status-*` 主题变量 |

## 复用接入点

- `QuickSettingsModal`：`pages/chat/index.tsx`、`pages/workspace-tasks/index.tsx`、`pages/workspace/[id]/index.tsx`、`pages/agent-adapters/index.tsx`（均为懒加载以保护 Chat 首屏体积预算）。
- `McpBindingCreatePanel` / `McpBindingEditorPanel`：`pages/chat/components/AgentCreateDrawer.tsx`、`pages/chat/components/AgentQuickEditDrawer.tsx`。
