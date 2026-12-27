# PuddingPlatformAdmin / src / pages / workspace-tasks 代码地图

> 上级索引：[pages](../code_map.md) · 定位：工作区任务看板与统一流水线工作台（列表、表格、看板、DAG 流程图与流水线运行、阶段子代理对话监控抽屉、调度中心抽屉、安全 Markdown 呈现与任务编辑/详情抽屉）。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [index.tsx](index.tsx) · [工作区加载](useTaskWorkspace.ts) | 组装工作台、详情与流水线，按工作区和入口重置状态 | Studio 任务标签和独立路由共用，禁止工作区外静态导入（防 `common-async` 泄漏） |
| [顶部导航](TaskSectionTabs.tsx) · [缺陷与快速提 Bug](useWorkbenchDefects.ts) · [视图与筛选](TaskViewToolbar.tsx) | 任务、缺陷与自动化分区，四种任务视图与目录筛选 | 按需读取缺陷模块，保留未闭环数量 |
| [详情与实时同步](useTaskSync.ts) · [单卡操作](useTaskCommands.ts) · [指派与失败弹窗](TaskCommandDialogs.tsx) · [批量操作](useTaskBatchActions.tsx) | 工作区订阅、当前卡刷新、操作结果处理 | 切卡复用订阅，列表成员与总数以服务端重查为准 |
| [taskDisplay.tsx](../../components/tasks/taskDisplay.tsx) · [表格进度与依赖胶囊](taskDisplay.tsx) · [DefectWorkbenchView.tsx](DefectWorkbenchView.tsx) · [QuickBugModal.tsx](QuickBugModal.tsx) | 人类可读编号格式化（`#256` / `#256_01`）、缺陷 `BUG`+严重度（S0~S3）徽标、子任务进度条与前置依赖编号胶囊、缺陷管理专属工作台与快速提 Bug 弹窗 | 共享编号/缺陷徽标位于 `components/tasks/`，防止跨 chunk 泄漏到 `common-async`；未返回 `displayKey` 时降级短 ID |
| [子任务面板](Subtasks.tsx) · [层级查询与偏好](useTaskFamilies.ts) | 跨页补齐任务与子任务，按工作区和视图记住折叠状态 | 只允许两级，筛选时补入的上级不计入匹配数 |
| [TaskList.tsx](TaskList.tsx) · [TaskNavigator.tsx](TaskNavigator.tsx) · [TaskBulk.tsx](TaskBulk.tsx) | 模块树、标签、排期、收藏筛选，跨页多选与拖放 | [筛选与分批规则](workbench.ts)按每批 200 条提交，指派仍走资源检查 |
| [TaskDagView.tsx](TaskDagView.tsx) · [拓扑布局](taskDagLayout.ts) · [依赖契约](../../services/taskDagApi.ts) | 懒加载画布，箭头从先决任务指向后续任务。四视图共用[整图查询](../../components/tasks/useTaskDag.ts)，[依赖编辑器](../../components/tasks/TaskDependencyEditor.tsx)供工作台和 Studio 复用 |
| [useTaskOrganization.ts](useTaskOrganization.ts) · [taskOrganizationApi.ts](../../services/platform/taskOrganizationApi.ts) | 工作区组织数据、按单读取的标签和整图派生的依赖状态 | 限制并发，查询切换后丢弃旧结果 |
| [TaskReviewTools.tsx](TaskReviewTools.tsx) | 右侧分栏与抽屉共用问题转化和验收清单。置顶[交付验收单](../../components/tasks/DeliveryReceipt.tsx)只读本版核验结果 | 以单据编号隔离草稿，转化携带原版本 |
| [WorkflowLaunchDrawer.tsx](WorkflowLaunchDrawer.tsx) · [usePipelineLlmRouteOptions.ts](../../components/pipeline/usePipelineLlmRouteOptions.ts) | 全新「发起任务 / Workflow」抽屉（默认派生子代理多阶段 Workflow、启动时显式指定/覆盖执行与检查器模型路由，显式支持 `agent.main` 路由直达主代理）与已启用 LLM 路由加载 Hook | — |
| [WorkflowStudioView.tsx](../../components/pipeline/WorkflowStudioView.tsx) | 基于 `@xyflow/react` 的可视化 Workflow 编排器（15 类分组可搜索组件含 Jev 分类/打分/判断、代码编译执行、HTTP、计数器、条件分支、延迟与模板变换；左右侧栏可折叠、四色多终态语义端口拉线、画布 ⇄ YAML ⇄ JSON 同步） | 保持在 `workspace-tasks/` 延迟加载边界内 |
| [WorkflowEventsHubView.tsx](WorkflowEventsHubView.tsx) | 事件与 Hook 中心（事件源全景、触发规则路由表、自定义事件与 Hook 库、实时投递审计流与重放演练台） | — |
| [WorkspaceSchedulesView.tsx](WorkspaceSchedulesView.tsx) · [ScheduleEditorDrawer.tsx](ScheduleEditorDrawer.tsx) · [ScheduleRunsDrawer.tsx](ScheduleRunsDrawer.tsx) · [scheduleCron.ts](scheduleCron.ts) | 顶栏「定时计划」Tab：列表、可视化 5 段 Cron 编辑器与未来 3 次预览抽屉、运行记录抽屉及 `ReadOnly`/系统计划写保护 | 对齐 [schedulesApi.ts](../../services/platform/schedulesApi.ts) 冻结契约，最短间隔 ≥ 5 分钟 |
| [TaskPipelineView.tsx](TaskPipelineView.tsx) · [PipelineNodeMonitorDrawer.tsx](PipelineNodeMonitorDrawer.tsx) | 任务流运行拓扑（待处理节点、实时 SSE 订阅、多终态分支标签）与参考 `deepseek-ai/chat-demo` 的阶段监控/对话/Handoff/一键交主代理接管抽屉 | — |
| [pipelineApi.ts](../../services/platform/pipelineApi.ts) · [pipelineTypes.ts](../../services/platform/pipelineTypes.ts) · [TaskPipelineView.test.tsx](TaskPipelineView.test.tsx) | 流水线控制面 REST 客户端、枚举归一与流水线前端单测 | — |
| [TaskBoard.tsx](TaskBoard.tsx) · [TaskColumn.tsx](TaskColumn.tsx) · [TaskCard.tsx](TaskCard.tsx) · [TaskTable.tsx](TaskTable.tsx) | [目录查询](../../components/tasks/useTaskCatalog.ts)与 Studio 共用游标、全量计数和[进展文案](../../components/tasks/taskProgress.ts)。[工作区筛选](WorkspaceTaskFilters.tsx)由后端在分页前执行 | 列头下钻使用执行摘要分区，保留其他条件。详情抽屉沿用列表窗口，事件触发原筛选重查 |
| [智能体侧栏](AgentTaskSidebar.tsx) · [冲突预警](TaskConflicts.tsx) | 在办卡直达详情，派单与启动前复查写入范围、工作树和分支 | [共享接口](../../services/platform/taskResourcesApi.ts)也供 Studio 调用 |
| [TaskInboxSummary.tsx](TaskInboxSummary.tsx) | [个人收件箱](../../components/tasks/useTaskInbox.ts)按卡显示[待我确认](../../components/tasks/ConfirmationCard.tsx)，同卡多项独立作答 | 与流水线待处理节点计数分开 |
| [TaskDetailsDrawer.tsx](TaskDetailsDrawer.tsx) · [TaskEditorDrawer.tsx](TaskEditorDrawer.tsx) | 任务详情内嵌[专属对话](../chat/studio/TaskOwnerPanel.tsx)，新建默认[直启](../../services/platform/taskLaunch.ts)，可切换仅创建待办。详情抽屉（[讨论与流转备注](../../components/tasks/taskPosts.ts)、Markdown、验收标准与审计）与编辑抽屉（实时预览、高级路由字段默认折叠 `forceRender`） | [独立结案操作](../../components/TaskConclusionActions.tsx)与 Studio 共用，状态编辑不可直接验收或关闭 |
| [TaskMarkdown.tsx](TaskMarkdown.tsx) · [styles.ts](styles.ts) | 安全 Markdown 渲染器（禁用 `rehype-raw`、链接 `noopener`）、`stripMarkdownPreview` 摘要清洗与双主题样式表 | 消费 `--pudding-chat-*` token |
| [六阶段项目室](../../components/tasks/TaskStageRoom.tsx) · [调度与验收](DispatchSettings.tsx) · [批量应用策略](BatchPolicyDialog.tsx) | [阶段契约](../../services/taskStageV2Api.ts)供 Studio 和独立工作台共用。审批使用阶段版本，打回使用任务版本，节流使用工作区修订号 |
| [SchedulerDrawer.tsx](SchedulerDrawer.tsx) | 调度中心：权威状态、候选决策码、Pause/Resume/Scan/Repair 与 revision CAS 策略表单 | 服务端结构化命令为准，不在浏览器复制状态机 |
| [TaskEventTimeline.tsx](TaskEventTimeline.tsx) · [TaskExecutionLink.tsx](TaskExecutionLink.tsx) | 任务事件时间线与执行链路跳转 | — |
| [事件分流](api.ts) · [任务事件订阅](../../services/platform/taskWatch.ts) · [types.ts](types.ts) · [sse.test.ts](sse.test.ts) | 任务看板 API、类型定义与 SSE 同步 | 全局事件 Id 用于续传和去重，sequence 仅在单卡内排序 |
