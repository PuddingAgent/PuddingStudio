# PuddingPlatformAdmin / src / pages 代码地图

> 上级索引：[src](../code_map.md) · 定位：业务页面总路由，大型页面拆入各自子级地图。

## 子级索引

| 页面目录 | 职责 | 地图入口 |
|----------|------|----------|
| `chat/` | 主对话工作台（事件投影、虚拟化消息流、语音输入输出、Goal/评审与交互面板） | [chat/code_map.md](chat/code_map.md) |
| `/deliverable-preview` | 独立窗口复用聊天交付物的只读文件预览 | [deliverable-preview.tsx](deliverable-preview.tsx) |
| `workflows/` | 独立全屏 Workflow 任务看板与编排工作台页面（`/workflows`、`/workspace/:id/workflows`，支持工作区切换与返回对话） | [workflows/index.tsx](workflows/index.tsx) |
| `workspace-tasks/` | Workflow-First 统一任务工作台（`运行与任务流 \| Workflow 编排器 \| 事件与 Hook`、15 类分组基础组件含 Jev 算子、阶段监控抽屉与调度中心） | [workspace-tasks/code_map.md](workspace-tasks/code_map.md) |

## 其他核心业务页面

| 目录 | 职责 |
|------|------|
| [workspace/](workspace/) · [workspace-entry/](workspace-entry/) | 工作区配置、Agent 管理、渠道信任设置（`ChannelTrustSettings.tsx`）与工作区入口；新建/编辑工作区（含 `team-management` 抽屉、`chat` 新建弹窗）统一接入项目基路径选择器 `WorkspacePathPicker`，列表与详情概览展示基路径 |
| [orchestration/](orchestration/) · [subagent-team/](subagent-team/) | 多 Agent 编排画布、版本修订与子代理团队视图 |
| [llm-resource-pool/](llm-resource-pool/) · [voice-models/](voice-models/) | LLM 资源池（API 服务商 / 本机 CLI 提供方 / 全局模型池三页签）与语音模型配置 |
| [capability-management/](capability-management/) · [skill-management/](skill-management/) · [tool-approval/](tool-approval/) | 可执行工具插件管理、Skill 市场与工具审批规则 |
| [memory-library/](memory-library/) · [index-status/](index-status/) · [storage/](storage/) | 记忆库管理、代码/全文索引状态与 Core 存储治理 |
| [access-token-management/](access-token-management/) · [agent-adapters/](agent-adapters/) · [keyvault/](keyvault/) | External Token、外部 Agent AK/SK 接入与 KeyVault 凭据管理 |
| [agent-template-settings/](agent-template-settings/) · [global-agent-template/](global-agent-template/) · [workspace-agent-template/](workspace-agent-template/) | 全局与工作区 Agent 模板管理 |
| [stats/](stats/) · [diagnostics/](diagnostics/) · [runtime-management/](runtime-management/) · [session/](session/) | Token 用量统计、错误与执行诊断、运行时与会话管理 |
| [bootstrap/](bootstrap/) · [home/](home/) · [user/](user/) · [账号安全](account/security/) · [user-management/](user-management/) · [role-management/](role-management/) · [team-management/](team-management/) · [home-assistant/](home-assistant/) | 初始化引导、首页、账号角色团队与智能家居页 |
