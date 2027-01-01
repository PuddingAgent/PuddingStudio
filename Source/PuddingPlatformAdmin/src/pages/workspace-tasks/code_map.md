# PuddingPlatformAdmin / src / pages / workspace-tasks 代码地图

> 上级索引：[pages](../code_map.md) · 定位：工作区任务看板与统一流水线工作台（列表、表格、看板、DAG 流程图与流水线运行、阶段子代理对话监控抽屉、调度中心抽屉、安全 Markdown 呈现与任务编辑/详情抽屉）。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [index.tsx](index.tsx) · [工作区加载](useTaskWorkspace.ts) | 组装工作台、详情与流水线，按工作区和入口重置状态 | Studio 任务标签和独立路由共用，禁止工作区外静态导入（防 `common-async` 泄漏） |
| [顶部导航](TaskSectionTabs.tsx) · [缺陷与快速提 Bug](useWorkbenchDefects.ts) · [视图与筛选](TaskViewToolbar.tsx) | 任务、待分诊、缺陷与自动化分区，四种任务视图与目录筛选 | 待分诊与未闭环缺陷复用不受搜索限制的目录计数 |
| [详情与实时同步](useTaskSync.ts) · [单卡操作](useTaskCommands.ts) · [指派与失败弹窗](TaskCommandDialogs.tsx) · [批量操作](useTaskBatchActions.tsx) | 工作区订阅、当前卡刷新、操作结果处理 | 切卡复用订阅，列表成员与总数以服务端重查为准 |
| [编号与徽标](../../components/tasks/taskDisplay.tsx) · [表格进度与依赖](taskDisplay.tsx) | [任务编号](../../components/tasks/taskNumber.ts)、缺陷徽标、子任务进度及前置依赖 | 共用徽标避免进入 `common-async`。[编号查询](../../components/tasks/useTaskNumbers.ts)优先用 `displayKey`，其次组合主子编号，缺失时隐藏 |
| [缺陷工作台](DefectWorkbenchView.tsx) · [快速提 Bug](QuickBugModal.tsx) | 处理缺陷与新建缺陷弹窗 | — |
| [子任务面板](Subtasks.tsx) · [层级查询与偏好](useTaskFamilies.ts) | 跨页补齐任务与子任务，按工作区和视图记住折叠状态 | 只允许两级，筛选时补入的上级不计入匹配数 |
| [TaskList.tsx](TaskList.tsx) · [TaskNavigator.tsx](TaskNavigator.tsx) · [TaskBulk.tsx](TaskBulk.tsx) | 模块树、标签、排期、收藏筛选，跨页多选与拖放 | [筛选与分批规则](workbench.ts)按每批 200 条提交，指派仍走资源检查 |
| [TaskDagView.tsx](TaskDagView.tsx) · [拓扑布局](taskDagLayout.ts) · [依赖契约](../../services/taskDagApi.ts) | 画布懒加载，四视图共用[整图查询](../../components/tasks/useTaskDag.ts) | 箭头由前置指向后续任务。[依赖编辑器](../../components/tasks/TaskDependencyEditor.tsx)供工作台与 Studio 共用 |
| [useTaskOrganization.ts](useTaskOrganization.ts) · [taskOrganizationApi.ts](../../services/platform/taskOrganizationApi.ts) | 工作区组织数据、按单读取的标签和整图派生的依赖状态 | 限制并发，查询切换后丢弃旧结果 |
| [TaskReviewTools.tsx](TaskReviewTools.tsx) | 右侧分栏与抽屉共用问题转化和验收清单。置顶[交付验收单](../../components/tasks/DeliveryReceipt.tsx)只读本版核验结果 | 以单据编号隔离草稿，转化携带原版本 |
| [发起任务与 Workflow](WorkflowLaunchDrawer.tsx) · [模型路由加载](../../components/pipeline/usePipelineLlmRouteOptions.ts) | 默认派生多阶段子代理，启动时可覆盖执行与检查器模型路由 | 加载已启用路由，`agent.main` 直达主代理 |
| [WorkflowStudioView.tsx](../../components/pipeline/WorkflowStudioView.tsx) | `@xyflow/react` 编排器，15 组可搜索组件含 Jev 分类、打分与判断，代码执行、HTTP、计数、分支、延迟与模板变换 | 支持折叠侧栏、四色多终态连线和画布 ⇄ YAML ⇄ JSON 同步。窄屏只读预览已保存模板。保持在 `workspace-tasks/` 延迟加载边界内 |
| [WorkflowEventsHubView.tsx](WorkflowEventsHubView.tsx) | 事件与 Hook 中心（事件源全景、触发规则路由表、自定义事件与 Hook 库、实时投递审计流与重放演练台） | — |
| [定时计划](WorkspaceSchedulesView.tsx) · [编辑](ScheduleEditorDrawer.tsx) · [记录](ScheduleRunsDrawer.tsx) · [Cron](scheduleCron.ts) | 列表、五段 Cron 可视化编辑和未来三次预览、运行记录，只读与系统计划写保护 | 对齐[计划接口](../../services/platform/schedulesApi.ts)，最短间隔 5 分钟 |
| [任务流拓扑](TaskPipelineView.tsx) · [节点监控](PipelineNodeMonitorDrawer.tsx) | 待处理节点、实时 SSE、多终态分支标签，以及阶段监控、对话、交接与主代理接管抽屉 | 交互参考 `deepseek-ai/chat-demo` |
| [pipelineApi.ts](../../services/platform/pipelineApi.ts) · [pipelineTypes.ts](../../services/platform/pipelineTypes.ts) · [TaskPipelineView.test.tsx](TaskPipelineView.test.tsx) | 流水线控制面 REST 客户端、枚举归一与流水线前端单测 | — |
| [看板](TaskBoard.tsx) · [列](TaskColumn.tsx) · [卡片](TaskCard.tsx) · [表格](TaskTable.tsx) · [窄屏列表](MobileTaskCards.tsx) | 与 Studio 共用[目录](../../components/tasks/useTaskCatalog.ts)、游标和计数 | [进展](../../components/tasks/taskProgress.ts)按分区下钻，保留筛选。[查看改动](../../components/git/GitButton.tsx)按交付编号定位快照 |
| [工作区筛选](WorkspaceTaskFilters.tsx) | 后端分页前筛选，详情抽屉沿用列表窗口 | 事件触发原筛选重查 |
| [智能体侧栏](AgentTaskSidebar.tsx) · [冲突预警](TaskConflicts.tsx) | 在办卡直达详情，派单与启动前复查写入范围、工作树和分支 | [共享接口](../../services/platform/taskResourcesApi.ts)也供 Studio 调用 |
| [TaskInboxSummary.tsx](TaskInboxSummary.tsx) · [个人收件箱](../../components/tasks/useTaskInbox.ts) | 按卡显示[待我确认](../../components/tasks/ConfirmationCard.tsx)，同卡多项独立作答 | 阶段提醒保留原任务版本和交付轮次，实时更新不得替用户切换审阅对象 |
| [详情弹窗](TaskDetailsDrawer.tsx) · [统一任务详情](../chat/studio/TaskRoom.tsx) · [操作与编号](../chat/studio/TaskRoomHeader.tsx) | Studio 标签与独立工作台共用详情主体，弹窗管理选中、翻页和编辑返回 | 展示和复制业务编号，内部编号仅在技术信息中显示。状态编辑不可直接验收或关闭 |
| [描述和验收标准](../../components/markdown/PuddingMarkdownEditor.tsx) | [快速提 Bug](QuickBugModal.tsx)展开时保留草稿和插图 | [任务创作台](../../components/tasks/TaskEditorWorkspace.tsx)有图片待上传时阻止提交 |
| [独立页编辑抽屉](TaskEditorDrawer.tsx) · [建单规则](../../components/tasks/taskIntent.ts) | 需求和缺陷可分阶段推进、[指派](../../services/platform/taskLaunch.ts)或存为待办。显式设置优先 | 仅有明确修改范围的缺陷走快速修复。范围来自手填路径或所选模块预设 |
| [TaskMarkdown.tsx](TaskMarkdown.tsx) · [styles.ts](styles.ts) | 复用[共享渲染](../../components/markdown/RichMarkdown.tsx)与 `stripMarkdownPreview` | 原始 HTML 按文字显示，图片限当前工作区，外链使用 `noopener` |
| [六阶段项目室](../../components/tasks/TaskStageRoom.tsx) · [调度与验收](DispatchSettings.tsx) · [批量应用策略](BatchPolicyDialog.tsx) | [阶段契约](../../services/taskStageV2Api.ts)供 Studio 和独立工作台共用 | 审批与跨阶段打回同时核对任务和阶段版本，节流使用工作区修订号 |
| [SchedulerDrawer.tsx](SchedulerDrawer.tsx) | 调度中心：权威状态、候选决策码、Pause/Resume/Scan/Repair 与 revision CAS 策略表单 | 服务端结构化命令为准，不在浏览器复制状态机 |
| [TaskEventTimeline.tsx](TaskEventTimeline.tsx) · [TaskExecutionLink.tsx](TaskExecutionLink.tsx) | 任务事件时间线与执行链路跳转 | — |
| [事件分流](api.ts) · [任务事件订阅](../../services/platform/taskWatch.ts) · [看板投影](types.ts) · [sse.test.ts](sse.test.ts) | 任务看板 API、[共享契约](../../contracts/tasks.ts)与 SSE 同步 | 全局事件 Id 用于续传和去重，sequence 仅在单卡内排序 |
