# PuddingPlatformAdmin / src / pages 代码地图

> 上级索引：[src](../code_map.md) · 定位：业务页面总路由，大型页面拆入各自子级地图。

## 子级索引

| 页面目录 | 职责 | 地图入口 |
|----------|------|----------|
| `chat/` | 主对话工作台（事件投影、虚拟化消息流、语音输入输出、Goal/评审与交互面板） | [chat/code_map.md](chat/code_map.md) |
| `/deliverable-preview` | 独立窗口复用聊天交付物的只读文件预览 | [deliverable-preview.tsx](deliverable-preview.tsx) |
| `workflows/` | 独立全屏 Workflow 任务看板与编排工作台（`/workflows`、`/workspace-tasks`、`/workspace/:id/workflows` 共用工作区权限校验） | [workflows/index.tsx](workflows/index.tsx) |
| `workspace-tasks/` | Workflow-First 统一任务工作台（`运行与任务流 \| Workflow 编排器 \| 事件与 Hook`、15 类分组基础组件含 Jev 算子、阶段监控抽屉与调度中心） | [workspace-tasks/code_map.md](workspace-tasks/code_map.md) |

## 其他核心业务页面

| 目录 | 职责 |
|------|------|
| [workspace-portal/](workspace-portal/index.tsx) | 独立反馈门户与制成品中心。查看者、反馈者、测试从此进入，开发者与主管可从研发台打开发布页 |
| [workspace/](workspace/) · [workspace-entry/](workspace-entry/) | 工作区配置、Agent 管理、渠道信任设置（`ChannelTrustSettings.tsx`）与工作区入口；新建/编辑工作区（含 `team-management` 抽屉、`chat` 新建弹窗）统一接入项目基路径选择器 `WorkspacePathPicker`，列表与详情概览展示基路径 |
| [orchestration/](orchestration/) · [subagent-team/](subagent-team/) | 多 Agent 编排画布、版本修订与子代理团队视图 |
| [llm-resource-pool/](llm-resource-pool/) · [voice-models/](voice-models/) | LLM 资源池（API 服务商 / 本机 CLI 提供方 / 全局模型池三页签）与语音模型配置 |
| [工具插件](capability-management/) · [技能](skill-management/) · [工具审批](tool-approval/) | 可执行工具插件管理、Skill 市场与工具审批规则 |
| [memory-library/](memory-library/) · [index-status/](index-status/) · [storage/](storage/) | 记忆库管理、代码/全文索引状态与 Core 存储治理 |
| [access-token-management/](access-token-management/) · [agent-adapters/](agent-adapters/) · [keyvault/](keyvault/) | External Token、外部 Agent AK/SK 接入与 KeyVault 凭据管理 |
| [模板设置](agent-template-settings/) · [全局模板](global-agent-template/) · [工作区模板](workspace-agent-template/) | 全局与工作区 Agent 模板管理 |
| [stats/](stats/) · [diagnostics/](diagnostics/) · [runtime-management/](runtime-management/) · [session/](session/) | Token 用量统计、错误与执行诊断、运行时与会话管理 |
| [工作节点](execution-nodes/index.tsx) · [智能体绑定](execution-nodes/NodeBindingModal.tsx) | 节点筛选和工作区内的绑定管理。与[工作节点选择器](../components/WorkNodeSelect/index.tsx)共用命令行工具匹配规则。失联冲突需再次确认才能强制切回本机 |
| [加入节点](execution-nodes/JoinNodeModal.tsx) · [运维指引](execution-nodes/NodeOpsGuideModal.tsx) | 离线安装和直连仅展示和复制命令。[吊销确认](execution-nodes/RevokeNodeModal.tsx)前复核绑定与运行情况 |
| [初始化](bootstrap/) · [首页](home/) · [登录](user/) · [账号安全](account/security/) | 初始化引导、首页、登录与账号安全 |
| [用户](user-management/) · [角色](role-management/) · [团队](team-management/) | 用户、角色与团队管理 |
| [智能家居](home-assistant/) | 智能家居页 |
